using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
// dnlib mirrors these enum names in dnlib.DotNet; alias so they don't clash with System.Reflection.
using TypeAttributes = dnlib.DotNet.TypeAttributes;
using MethodAttributes = dnlib.DotNet.MethodAttributes;
using MethodImplAttributes = dnlib.DotNet.MethodImplAttributes;
using FieldAttributes = dnlib.DotNet.FieldAttributes;

namespace DynamicMethodInspector
{
    /// <summary>Everything the rebuilder needs, snapshotted from a DynamicMethod in-process.</summary>
    internal sealed class MethodData
    {
        public string Name = "DynMethod";
        public Type ReturnType;
        public Type[] ParamTypes = new Type[0];
        /// <summary>
        /// Parameter names from DefineParameter(), parallel to ParamTypes; entries may be null.
        /// Without these dnSpy has nothing to show but A_0, A_1, ... in the decompiled signature.
        /// </summary>
        public string[] ParamNames = new string[0];
        public byte[] IL;
        public int MaxStack;
        public bool InitLocals = true;
        public byte[] LocalSig;
        public object Scope;                  // DynamicScope
        public Module OwnerModule;            // DynamicMethod.Module, fallback for signature tokens
        public List<EhClause> Clauses = new List<EhClause>();

        /// <summary>
        /// Non-fatal problems noticed while extracting. The rebuilder appends its own and then
        /// emits the whole list INTO the rebuilt assembly (see AssemblyRebuilder.EmitWarnings), so
        /// they are visible to someone who only ever sees the .dll in dnSpy.
        /// </summary>
        public List<string> Warnings = new List<string>();
    }

    /// <summary>Thrown when the IL uses a construct we deliberately don't rebuild (calli, vararg,
    /// nested DynamicMethod). The caller falls back to the plain IL text dump instead of emitting a
    /// half-valid assembly that would decompile to something subtly wrong.</summary>
    internal sealed class RebuildUnsupportedException : Exception
    {
        public RebuildUnsupportedException(string msg) : base(msg) { }
    }

    /// <summary>
    /// Rebuilds a DynamicMethod into a real assembly using dnlib, so dnSpy can open it like any
    /// other DLL and show BOTH the IL and the decompiled C# through its normal pipeline.
    ///
    /// Runs in the debuggee (where the DynamicMethod's tokens resolve to real members). Each
    /// dynamic token is resolved to a live Type / MethodBase / FieldInfo and imported into the new
    /// module with dnlib's reflection Importer, so cross-assembly references keep their real
    /// identities and decompile with correct names.
    ///
    /// ==================== v2.4 FIXES ====================
    ///
    /// (H) KeepOldMaxStack. See <see cref="BuildMethodBody"/>.
    /// (B) Unresolvable branch targets. See <see cref="BuildMethodBody"/>.
    /// (E) Exception-handler end offsets. See <see cref="BuildExceptionHandlers"/>.
    /// (C) switch operand bounds. See <see cref="DecodeIL"/>.
    /// (K/L) The corlib assembly reference. See <see cref="CreateCorLibRef"/> and
    ///       <see cref="RemapCoreLibReferences"/>.
    /// (5) ldtoken / ldftn of a nested DynamicMethod now warns. See <see cref="ImportTok"/> and
    ///     <see cref="ImportMethod"/>.
    /// </summary>
    internal static class AssemblyRebuilder
    {
        /// <summary>
        /// Touch dnlib so it is loaded and JITted. Called from a separate, cheap func-eval before
        /// the real extraction, so the expensive cold start doesn't have to fit inside one
        /// evaluation timeout.
        /// </summary>
        public static void Warmup()
        {
            var mod = new ModuleDefUser("warmup.dll", Guid.NewGuid(), CreateCorLibRef());
            var asm = new AssemblyDefUser("warmup", new Version(1, 0, 0, 0));
            asm.Modules.Add(mod);
            var importer = new Importer(mod);
            importer.ImportAsTypeSig(typeof(string));
            var td = new TypeDefUser("W", "W", mod.CorLibTypes.Object.ToTypeDefOrRef());
            mod.Types.Add(td);
            var m = new MethodDefUser("M", MethodSig.CreateStatic(mod.CorLibTypes.Void),
                MethodImplAttributes.IL | MethodImplAttributes.Managed,
                MethodAttributes.Public | MethodAttributes.Static);
            td.Methods.Add(m);
            m.Body = new CilBody();
            m.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
            m.Body.UpdateInstructionOffsets();
            using (var ms = new MemoryStream())
                mod.Write(ms);
        }

        /// <summary>
        /// Rebuild and write the module to a file. Kept for the legacy / fallback path and for
        /// anyone driving the engine manually from the Watch window.
        /// </summary>
        public static string Rebuild(MethodData d, string outPath)
        {
            ModuleDef mod = BuildModule(d, forExecution: false);
            mod.Write(outPath);
            return outPath;
        }

        /// <summary>
        /// Rebuild the module and serialise it into a byte[] instead of a file.
        ///
        /// This is the path the dnSpy extension uses: the PE image never touches the debuggee's
        /// disk, it is handed straight back through the func-eval result and read out of the
        /// debuggee's heap by the extension.
        /// </summary>
        public static byte[] RebuildToBytes(MethodData d) => RebuildToBytes(d, forExecution: false);

        /// <summary>
        /// <paramref name="forExecution"/> switches the module from "something to read" to
        /// "something to run" (the A-1 replica path, see <see cref="Replica"/>). It does two things
        /// and only two:
        ///
        ///  * emits <c>IgnoresAccessChecksToAttribute</c> for every assembly the rebuilt code
        ///    touches. The original ran with <c>skipVisibility: true</c>, so it could read private
        ///    members; a real assembly cannot, and the JIT would throw MethodAccessException /
        ///    FieldAccessException at first call. (Honoured by CoreCLR. NOT honoured by .NET
        ///    Framework, which is a hard limit of the replica approach there.)
        ///
        ///  * makes every rebuilt method public, so Delegate.CreateDelegate can bind to them from
        ///    outside the assembly.
        ///
        /// Both are deliberately OFF for the ordinary "view the IL and C#" path: an extra attribute
        /// type in the tree is clutter when all you want to do is read the code.
        /// </summary>
        public static byte[] RebuildToBytes(MethodData d, bool forExecution)
        {
            ModuleDef mod = BuildModule(d, forExecution);
            using (var ms = new MemoryStream())
            {
                mod.Write(ms);
                return ms.ToArray();
            }
        }

        // ================================================================ corlib identity (K / L)

        /// <summary>
        /// The assembly reference the rebuilt module should use for System.Object, System.String,
        /// System.Int32 and every other type dnlib's <c>CorLibTypes</c> owns.
        ///
        /// WHY THIS EXISTS AT ALL. <c>new ModuleDefUser(name)</c> creates its CorLibTypes with
        /// <c>AssemblyRefUser.CreateMscorlibReferenceCLR20()</c> — literally
        /// <c>mscorlib, Version=2.0.0.0, PublicKeyToken=b77a5c561934e089</c>
        /// (dnlib 4.5.0: ModuleDef.cs:1462 -> CorLibTypes.cs:100-106 -> AssemblyRef.cs:321).
        /// And dnlib's reflection Importer maps EVERY primitive plus Object / String / Void /
        /// IntPtr / UIntPtr / TypedReference to <c>module.CorLibTypes.*</c>
        /// (dnlib 4.5.0: Importer.cs:206-222), whose TypeRefs are scoped to that very ref
        /// (CorLibTypes.cs:130-138).
        ///
        /// So v2.3 emitted, in every single rebuild:
        ///   * the container's base type System.Object, and
        ///   * every `box int` / `newarr object` / `castclass string` / `ldtoken typeof(int)`
        /// against `mscorlib 2.0.0.0`, a reference that only resolves if .NET Framework 3.5 is
        /// installed — while everything else went through the AssemblyRef that
        /// RemapCoreLibReferences produced. Two incompatible corlibs in one module.
        ///
        /// WHY THE VERSION MATTERS. dnSpy decides which framework a module targets in
        /// AssemblyResolver.GetFrameworkKind_AssemblyRefs. It only concludes FrameworkKind.DotNet
        /// when a System.Runtime ref is present AND
        /// <c>systemRuntimeVersion &gt;= minSystemRuntimeNetCoreVersion</c>, where that minimum is
        /// <c>4.1.0.0</c> (dnSpy 6.6.0: AssemblyResolver.cs:44,490). v2.3's remap wrote
        /// <c>System.Runtime 4.0.0.0</c> — the .NET Standard 1.0/1.1 facade version — which is
        /// BELOW that bar, so dnSpy fell through to the mscorlib branch, saw 2.0.0.0, and ended at
        /// FrameworkKind.Unknown: the generic GAC path rather than the .NET reference assemblies
        /// the remap was written to reach.
        ///
        /// So we now mint one coherent corlib reference for the runtime we are actually running in,
        /// use it for the module's CorLibTypes, and rewrite anything the Importer produced to match.
        /// </summary>
        private static AssemblyRef CreateCorLibRef()
        {
            try
            {
                if (IsDotNetFramework())
                {
                    // mscorlib 4.0.0.0 - dnSpy: mscorlibRef.Version.Major >= 4 -> DotNetFramework4.
                    return new AssemblyRefUser("mscorlib", new Version(4, 0, 0, 0),
                                               new PublicKeyToken("b77a5c561934e089"));
                }
                return new AssemblyRefUser("System.Runtime", GetSystemRuntimeVersion(),
                                           new PublicKeyToken("b03f5f7f11d50a3a"));
            }
            catch
            {
                // Never fail a rebuild over the choice of a reference; 4.2.2.0 is >= dnSpy's
                // 4.1.0.0 bar and maps to .NET Core 3.1's reference assemblies.
                return new AssemblyRefUser("System.Runtime", new Version(4, 2, 2, 0),
                                           new PublicKeyToken("b03f5f7f11d50a3a"));
            }
        }

        private static bool IsDotNetFramework()
        {
            try
            {
                // On .NET Framework the corlib is literally called mscorlib; on .NET Core / .NET 5+
                // it is System.Private.CoreLib.
                var n = typeof(object).Assembly.GetName().Name;
                if (string.Equals(n, "mscorlib", StringComparison.OrdinalIgnoreCase))
                    return true;
                string desc = FrameworkDescription();
                return desc != null && desc.IndexOf(".NET Framework", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        private static string FrameworkDescription()
        {
            try { return System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription; }
            catch { return null; }
        }

        /// <summary>
        /// The System.Runtime AssemblyRef version dnSpy associates with the running .NET runtime.
        /// The mapping is dnSpy's own (AssemblyResolver.cs:466-508), reproduced here so the
        /// rebuilt module lands on the right reference assemblies.
        /// </summary>
        private static Version GetSystemRuntimeVersion()
        {
            int major = 0, minor = 0;
            string desc = FrameworkDescription();   // ".NET Core 3.1.32", ".NET 8.0.4", ...
            if (!string.IsNullOrEmpty(desc))
            {
                int i = 0;
                while (i < desc.Length && !char.IsDigit(desc[i])) i++;
                int start = i;
                while (i < desc.Length && (char.IsDigit(desc[i]) || desc[i] == '.')) i++;
                string[] parts = desc.Substring(start, i - start).Split('.');
                if (parts.Length > 0) int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out major);
                if (parts.Length > 1) int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out minor);
            }
            if (major <= 0)
            {
                try { major = Environment.Version.Major; minor = Environment.Version.Minor; }
                catch { }
            }

            if (major >= 5)
                return new Version(major, 0, 0, 0);          // .NET 5+: System.Runtime == <major>.0.0.0
            if (major == 3 && minor >= 1)
                return new Version(4, 2, 2, 0);              // .NET Core 3.1
            if (major == 3 || (major == 2 && minor >= 1))
                return new Version(4, 2, 1, 0);              // .NET Core 2.1 / 2.2 / 3.0
            if (major == 2)
                return new Version(4, 2, 0, 0);              // .NET Core 2.0
            if (major == 1)
                return new Version(4, 1, 0, 0);              // .NET Core 1.x
            return new Version(4, 2, 2, 0);                  // unknown: stay above dnSpy's 4.1.0.0 bar
        }

        // ================================================================ module build

        private static ModuleDef BuildModule(MethodData d, bool forExecution)
        {
            if (d == null || d.IL == null)
                throw new RebuildUnsupportedException("no IL to rebuild");

            // Warnings raised while rebuilding are appended to whatever the extractor already
            // recorded, and the combined list is emitted into the module at the end. Everything
            // that follows reports into this list rather than silently degrading the output.
            var warnings = new List<string>();
            if (d.Warnings != null)
                warnings.AddRange(d.Warnings);

            string safeName = MakeIdentifier(d.Name);

            AssemblyRef corLibRef = CreateCorLibRef();

            // v2.4: the 3-arg ctor is what lets us choose the corlib ref; the 1-arg ctor hard-wires
            // mscorlib 2.0.0.0. See CreateCorLibRef.
            var mod = new ModuleDefUser(safeName + ".dll", Guid.NewGuid(), corLibRef)
            {
                Kind = ModuleKind.Dll,
                // dnSpy's .NET-Core detection additionally requires module.IsClr40Exactly, which is
                // exactly this string (dnlib MDHeaderRuntimeVersion.MS_CLR_40).
                RuntimeVersion = "v4.0.30319",
            };
            var asm = new AssemblyDefUser("DynMethodDump_" + safeName, new Version(1, 0, 0, 0));
            asm.Modules.Add(mod);

            var importer = new Importer(mod);

            var container = new TypeDefUser("DynMethodDump", "Container",
                mod.CorLibTypes.Object.ToTypeDefOrRef())
            {
                Attributes = TypeAttributes.Public | TypeAttributes.Abstract |
                             TypeAttributes.Sealed | TypeAttributes.Class,
            };
            mod.Types.Add(container);

            var ctx = new RebuildContext(mod, importer, container, warnings) { ForExecution = forExecution };

            // The root method is created first, so it is Methods[0] and any consumer that just
            // takes "the first static method with a body" still lands on the entry point even
            // though nested expansion may add several more after it.
            MethodDefUser root = ctx.CreateMethodShell(d, safeName, isRoot: true);
            BuildMethodBody(ctx, d, root);

            EmitEntryPointMarker(container, mod, root.Name.String);

            // Before RemapCoreLibReferences, not after: the warning fields are typed
            // System.String, so if adding them were ever to introduce a corlib AssemblyRef it must
            // still go through the remap below with everything else.
            EmitWarnings(container, mod, warnings);

            // On .NET Core/5+ the Importer produces AssemblyRefs to System.Private.CoreLib, which
            // dnSpy can't resolve to a reference assembly; the decompiled output then loses type
            // names. Rewrite those refs to the SAME identity CorLibTypes uses, so the module ends
            // up with exactly one corlib reference.
            RemapCoreLibReferences(mod, corLibRef);

            // AFTER the remap, so the attribute names the identities that actually end up in the
            // metadata rather than the pre-remap ones.
            if (forExecution)
                EmitIgnoresAccessChecksTo(mod, asm, importer, warnings);

            return mod;
        }

        /// <summary>
        /// Decode one method's IL into its (already created) MethodDef. Called for the root and,
        /// through <see cref="RebuildContext.GetOrCreateNested"/>, for every nested DynamicMethod
        /// reachable from it.
        /// </summary>
        private static void BuildMethodBody(RebuildContext ctx, MethodData d, MethodDefUser method)
        {
            if (d.IL == null)
                throw new RebuildUnsupportedException("no IL to rebuild");

            var body = new CilBody { InitLocals = d.InitLocals };
            method.Body = body;

            var scope = new DynamicScopeResolver(d.Scope, d.OwnerModule);
            var locals = BuildLocals(d, ctx.Importer, body, scope, ctx.Warnings);

            var instrs = new List<Instruction>();
            var offsetToInstr = new Dictionary<uint, Instruction>();
            var fixups = new List<BranchFixup>();

            DecodeIL(ctx, d.IL, scope, method, locals, instrs, offsetToInstr, fixups);
            EnsureLocalsForMacroForms(instrs, body, locals, ctx.Module);

            foreach (Instruction ins in instrs)
                body.Instructions.Add(ins);

            // ---------------------------------------------------------------- v2.4 (fix B)
            //
            // Resolve branch / switch targets now that every instruction exists — and CHECK them.
            //
            // v2.3 wrote `f.Instr.Operand = InstrAt(offsetToInstr, f.Target);` and moved on. When a
            // branch points into the middle of an instruction (a standard obfuscator trick), that
            // is silently null, and dnlib then fails the WHOLE module write:
            //   MaxStackCalculator.WriteStack(null, ...) sets hasError          (dnlib 4.5.0:161)
            //   -> MethodBodyWriterBase.GetMaxStack() calls Error(...)                     (:70)
            //   -> Metadata.Error -> GetLogger() == DummyLogger.ThrowModuleWriterException (:1402)
            //   -> ModuleWriterException
            // The caller catches it and falls back to a text dump, so nothing is silently corrupt —
            // but the whole method drops from "assembly + C#" to "plain text", and the message the
            // user sees is dnlib's "Error calculating max stack value... set CilBody.KeepOldMaxStack",
            // which names neither the instruction nor the offset and blames the wrong thing.
            //
            // The EH path a few lines below has always handled the identical trap explicitly. Now
            // the branch path does too: report the exact offsets and stub THIS method, so every
            // other method in the module still decompiles.
            string branchFailure = null;
            foreach (BranchFixup f in fixups)
            {
                if (f.IsSwitch)
                {
                    var targets = new Instruction[f.SwitchTargets.Length];
                    for (int i = 0; i < targets.Length; i++)
                    {
                        targets[i] = InstrAt(offsetToInstr, f.SwitchTargets[i]);
                        if (targets[i] is null && branchFailure is null)
                        {
                            branchFailure = "the switch at IL_" + Hex4(f.SourceOffset) + " has case " +
                                            i.ToString(CultureInfo.InvariantCulture) + " targeting IL_" +
                                            Hex4(f.SwitchTargets[i]) +
                                            ", which is not an instruction boundary";
                        }
                    }
                    f.Instr.Operand = targets;
                }
                else
                {
                    Instruction target = InstrAt(offsetToInstr, f.Target);
                    if (target is null && branchFailure is null)
                    {
                        branchFailure = "the branch at IL_" + Hex4(f.SourceOffset) + " targets IL_" +
                                        Hex4(f.Target) + ", which is not an instruction boundary";
                    }
                    f.Instr.Operand = target;
                }
            }

            if (branchFailure != null)
            {
                // v2.4.1: do NOT tell the analyst to look at "the IL text dump". On this path the
                // rebuild SUCCEEDS (that is the whole point of stubbing one method instead of
                // failing the module), so no text dump is produced at all. Point at the command
                // that actually yields one.
                EmitStubBody(ctx, method, "method '" + method.Name + "' was not rebuilt: " +
                                          branchFailure +
                                          ". Branching into the middle of an instruction is a common " +
                                          "obfuscation; to see the original bytes, use the " +
                                          "\"Copy DynamicMethod extractor expression\" command, which " +
                                          "produces the IL text dump");
                return;
            }

            // ---------------------------------------------------------------- v2.4 (fix H)
            //
            // KeepOldMaxStack. Without it dnlib IGNORES the value we just assigned and recomputes
            // the stack depth itself (dnlib 4.5.0 MethodBodyWriter.cs:126 -
            // `maxStack = keepMaxStack ? cilBody.MaxStack : GetMaxStack()`, with keepMaxStack
            // sourced from CilBody.KeepOldMaxStack at Metadata.cs:2053). Two consequences, both
            // bad for this tool specifically:
            //
            //   1. The MaxStack we went to the trouble of reading out of DynamicResolver.m_stackSize
            //      — the value the JIT itself used — was dead code.
            //   2. Any IL whose stack heights dnlib's calculator cannot reconcile failed the whole
            //      module write and dropped the method to a text dump. Obfuscated IL that the JIT
            //      accepted routinely does not reconcile; dnlib's own error message tells you to
            //      set this exact flag.
            //
            // We have the authoritative number, so we use it. Math.Min guards the ushort field:
            // MaxStack is `ushort` on CilBody (dnlib MethodBody.cs:97), so a hostile m_stackSize
            // above 65535 would otherwise wrap to a small value.
            body.KeepOldMaxStack = true;

            // v2.4.1: the floor of 8 used to apply unconditionally, so a method whose runtime
            // MaxStack really was 1 got written as 8. Now that dnlib actually USES this number,
            // the reported value is worth preserving exactly; 8 is only a fallback for when the
            // extractor could not read m_stackSize at all (it leaves 0 behind).
            if (d.MaxStack > 0)
            {
                body.MaxStack = (ushort)Math.Min(d.MaxStack, ushort.MaxValue);
                if (d.MaxStack > ushort.MaxValue)
                {
                    ctx.Warnings.Add("the reported maximum stack depth (" +
                                     d.MaxStack.ToString(CultureInfo.InvariantCulture) +
                                     ") does not fit in a method header and was clamped to 65535");
                }
            }
            else
            {
                body.MaxStack = 8;
                ctx.Warnings.Add("the runtime did not report a maximum stack depth for this " +
                                 "method; 8 was assumed");
            }

            BuildExceptionHandlers(d, scope, ctx.Importer, body, offsetToInstr, ctx.Warnings,
                                   d.IL.Length);

            // dnlib recomputes instruction offsets on write; this keeps them consistent for any
            // code that inspects the body before then.
            //
            // NOTE (v2.4): dnlib does NOT re-select short vs long branch forms. It writes whatever
            // opcode it is given and reports an error if the displacement no longer fits
            // (MethodBodyWriterBase.cs:368-376). That is safe here only because we reproduce the
            // original instruction stream 1:1, so every instruction keeps its original size. Any
            // future change that inserts, removes or resizes an instruction MUST call
            // body.SimplifyBranches() + body.OptimizeBranches() instead of relying on the writer.
            body.UpdateInstructionOffsets();
        }

        /// <summary>
        /// Name the entry point explicitly. Without nested expansion the container held exactly one
        /// method and "the first static method with a body" was an adequate way for the dnSpy
        /// extension to find it; it now holds one per expanded DynamicMethod, so the entry point
        /// says which it is rather than relying on emission order.
        /// </summary>
        private static void EmitEntryPointMarker(TypeDefUser container, ModuleDef mod, string rootName)
        {
            const FieldAttributes attrs = FieldAttributes.Public | FieldAttributes.Static |
                                          FieldAttributes.Literal | FieldAttributes.HasDefault;

            container.Fields.Add(new FieldDefUser(EntryPointFieldName,
                new FieldSig(mod.CorLibTypes.String), attrs)
            {
                Constant = new ConstantUser(rootName ?? string.Empty, ElementType.String),
            });
        }

        /// <summary>Field name the dnSpy extension looks for. Keep the two in sync.</summary>
        internal const string EntryPointFieldName = "__DynamicMethodInspector_ENTRYPOINT";

        // ================================================================ execution path only

        /// <summary>
        /// Define <c>System.Runtime.CompilerServices.IgnoresAccessChecksToAttribute</c> in the
        /// rebuilt module and apply it, at assembly level, once per referenced assembly.
        ///
        /// WHY THE MODULE HAS TO DEFINE IT ITSELF. The attribute is not in any BCL — it is a
        /// convention: CoreCLR's JIT looks up a custom attribute with that exact full name on the
        /// *calling* assembly and reads the assembly-name string out of its blob. So every assembly
        /// that wants the exemption ships its own copy of the type. That is what Roslyn does when
        /// you build with the corresponding feature, and it is what we do here.
        ///
        /// WHY IT IS NEEDED. The original ran as a DynamicMethod created with
        /// <c>skipVisibility: true</c>, which is how generated code reaches private fields and
        /// methods. The replica is an ordinary assembly, so the JIT enforces accessibility and the
        /// first call throws MethodAccessException / FieldAccessException. Obfuscated generated
        /// code touches private members constantly, so without this the replica path would fail on
        /// exactly the inputs it exists for.
        ///
        /// LIMIT. CoreCLR honours this. .NET Framework does not — its JIT has no notion of the
        /// attribute — so on .NET Framework a replica that touches private members will still
        /// throw. There is no equivalent escape hatch there; that is a real boundary of this
        /// approach, and it is reported as a warning rather than discovered at first call.
        /// </summary>
        private static void EmitIgnoresAccessChecksTo(ModuleDef mod, AssemblyDef asm,
                                                      Importer importer, List<string> warnings)
        {
            try
            {
                MethodDef ctor = DefineIgnoresAccessChecksToAttribute(mod, importer);
                if (ctor is null)
                    return;

                // One CA per distinct referenced assembly SIMPLE name (that is the form the
                // runtime compares), plus our own, harmlessly.
                var names = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                CollectReferencedAssemblyNames(mod, names, seen);

                foreach (string name in names)
                {
                    asm.CustomAttributes.Add(new CustomAttribute(ctor,
                        new CAArgument[] { new CAArgument(mod.CorLibTypes.String, new UTF8String(name)) }));
                }

                if (IsDotNetFramework())
                {
                    warnings.Add("this replica was built for execution on .NET Framework, whose JIT " +
                                 "does NOT honour IgnoresAccessChecksToAttribute. The original ran " +
                                 "with skipVisibility, so if it touches private members the replica " +
                                 "will throw MethodAccessException / FieldAccessException on its " +
                                 "first call. There is no workaround for this on .NET Framework");
                }
            }
            catch (Exception ex)
            {
                warnings.Add("IgnoresAccessChecksTo could not be emitted (" + ex.Message +
                             "); if the original relied on skipVisibility, the replica may throw " +
                             "MethodAccessException when it runs");
            }
        }

        /// <summary>
        /// <c>[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
        /// public class IgnoresAccessChecksToAttribute : Attribute { public IgnoresAccessChecksToAttribute(string assemblyName) {} }</c>
        ///
        /// The ctor does not store its argument on purpose: the runtime reads the value out of the
        /// custom-attribute BLOB in metadata, never by constructing the object, so a field would be
        /// dead weight. AttributeUsage is emitted anyway so the type is well formed for anything
        /// that reads it with reflection or decompiles it.
        /// </summary>
        private static MethodDef DefineIgnoresAccessChecksToAttribute(ModuleDef mod, Importer importer)
        {
            ITypeDefOrRef attributeBase;
            IMethod attributeCtor;
            try
            {
                attributeBase = importer.Import(typeof(Attribute));
                ConstructorInfo baseCtor = typeof(Attribute).GetConstructor(
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                    null, Type.EmptyTypes, null);
                if (baseCtor is null)
                    return null;
                attributeCtor = importer.Import((MethodBase)baseCtor);
            }
            catch { return null; }

            var td = new TypeDefUser("System.Runtime.CompilerServices",
                                     "IgnoresAccessChecksToAttribute", attributeBase)
            {
                Attributes = TypeAttributes.Public | TypeAttributes.Class |
                             TypeAttributes.BeforeFieldInit,
            };
            mod.Types.Add(td);

            var ctor = new MethodDefUser(".ctor",
                MethodSig.CreateInstance(mod.CorLibTypes.Void, mod.CorLibTypes.String),
                MethodImplAttributes.IL | MethodImplAttributes.Managed,
                MethodAttributes.Public | MethodAttributes.HideBySig |
                MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);
            ctor.ParamDefs.Add(new ParamDefUser("assemblyName", 1));
            td.Methods.Add(ctor);

            var body = new CilBody();
            ctor.Body = body;
            body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
            var call = new Instruction(OpCodes.Call);
            call.Operand = attributeCtor;
            body.Instructions.Add(call);
            body.Instructions.Add(OpCodes.Ret.ToInstruction());
            body.KeepOldMaxStack = true;
            body.MaxStack = 8;
            body.UpdateInstructionOffsets();

            TryAddAttributeUsage(mod, importer, td);
            return ctor;
        }

        private static void TryAddAttributeUsage(ModuleDef mod, Importer importer, TypeDefUser td)
        {
            try
            {
                ConstructorInfo usageCtor = typeof(AttributeUsageAttribute)
                    .GetConstructor(new Type[] { typeof(AttributeTargets) });
                if (usageCtor is null)
                    return;

                var ca = new CustomAttribute(
                    (ICustomAttributeType)importer.Import((MethodBase)usageCtor),
                    new CAArgument[]
                    {
                        new CAArgument(importer.ImportAsTypeSig(typeof(AttributeTargets)),
                                       (int)AttributeTargets.Assembly),
                    });
                ca.NamedArguments.Add(new CANamedArgument(false, mod.CorLibTypes.Boolean,
                    "AllowMultiple", new CAArgument(mod.CorLibTypes.Boolean, true)));
                td.CustomAttributes.Add(ca);
            }
            catch { /* cosmetic */ }
        }

        /// <summary>
        /// Distinct simple names of every assembly the rebuilt module references. Walks the
        /// structures we built rather than the metadata tables, for the same reason
        /// RemapCoreLibReferences does: this is a ModuleDefUser, its tables do not exist yet.
        /// </summary>
        private static void CollectReferencedAssemblyNames(ModuleDef mod, List<string> names,
                                                           HashSet<string> seen)
        {
            var refs = new List<AssemblyRef>();
            var visited = new HashSet<object>();

            foreach (TypeDef td in mod.Types)
            {
                CollectTypeDefOrRef(td.BaseType, refs, visited);
                foreach (FieldDef fd in td.Fields)
                {
                    FieldSig fsig = fd.FieldSig;
                    if (fsig is not null)
                        CollectSig(fsig.Type, refs, visited);
                }
                foreach (MethodDef md in td.Methods)
                {
                    CollectSig(md.MethodSig, refs, visited);
                    CilBody b = md.Body;
                    if (b is null) continue;
                    foreach (Local loc in b.Variables)
                        CollectSig(loc.Type, refs, visited);
                    foreach (Instruction ins in b.Instructions)
                        CollectOperand(ins.Operand, refs, visited);
                    foreach (ExceptionHandler eh in b.ExceptionHandlers)
                        CollectTypeDefOrRef(eh.CatchType, refs, visited);
                }
            }

            foreach (AssemblyRef ar in refs)
            {
                if (ar is null || UTF8String.IsNull(ar.Name))
                    continue;
                string n = ar.Name.String;
                if (seen.Add(n))
                    names.Add(n);
            }
        }

        // ---------------------------------------------------------------- nested expansion
        /// <summary>
        /// State shared by the root rebuild and every nested DynamicMethod it pulls in.
        ///
        /// A DynamicMethod's IL can call another DynamicMethod. The token resolves to the live
        /// DynamicMethod object, which has no metadata, so before v2.2 the rebuild simply gave up
        /// and the user got the IL text dump for the whole thing. But we are already running in the
        /// process that owns the scope, so the nested method can be extracted exactly like the root
        /// and emitted as a sibling static method, with a real <c>call</c> to it.
        ///
        /// Everything below exists to make that safe rather than merely possible:
        ///
        ///  * The nested map is keyed by REFERENCE identity and a method is registered in it
        ///    BEFORE its body is decoded. That is what terminates recursion: a self-recursive
        ///    dynamic method resolves its own token mid-decode and gets back the MethodDef that is
        ///    currently being built. Mutual recursion works for the same reason. Keying by name
        ///    would be wrong twice over — dynamic methods are very often all called "lambda_method",
        ///    and DynamicMethod does not override Equals, so the default comparer would already be
        ///    reference-based only by accident.
        ///
        ///  * Depth and count limits bound a hostile or pathological graph. Exceeding one does NOT
        ///    fail the rebuild: the method is emitted with its real signature and a throwing stub
        ///    body, so everything above it still decompiles.
        ///
        ///  * A nested method that cannot be rebuilt is stubbed individually rather than taking the
        ///    whole assembly down with it. Only a nested method whose SIGNATURE is unavailable is
        ///    fatal to its caller, because then the call site cannot be emitted correctly at all.
        /// </summary>
        private sealed class RebuildContext
        {
            internal readonly ModuleDef Module;
            internal readonly Importer Importer;
            internal readonly TypeDefUser Container;
            internal readonly List<string> Warnings;

            /// <summary>See AssemblyRebuilder.RebuildToBytes(MethodData, bool).</summary>
            internal bool ForExecution;

            private readonly Dictionary<object, MethodDefUser> _nested =
                new Dictionary<object, MethodDefUser>(ReferenceComparer.Instance);
            private readonly Dictionary<string, int> _usedNames =
                new Dictionary<string, int>(StringComparer.Ordinal);

            private int _depth;
            private int _nestedCount;

            /// <summary>How deep the call graph may go before nested methods become stubs.</summary>
            internal const int MaxDepth = 16;
            /// <summary>How many nested methods may be expanded in total.</summary>
            internal const int MaxNestedMethods = 64;

            internal RebuildContext(ModuleDef module, Importer importer, TypeDefUser container,
                                    List<string> warnings)
            {
                Module = module;
                Importer = importer;
                Container = container;
                Warnings = warnings;
            }

            private sealed class ReferenceComparer : IEqualityComparer<object>
            {
                internal static readonly ReferenceComparer Instance = new ReferenceComparer();
                // 'new' because object declares a static Equals(object, object); this is the
                // instance method IEqualityComparer<object> wants, and hiding is intended.
                public new bool Equals(object x, object y) { return ReferenceEquals(x, y); }
                public int GetHashCode(object obj)
                {
                    return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
                }
            }

            private string UniqueName(string baseName)
            {
                int n;
                if (!_usedNames.TryGetValue(baseName, out n))
                {
                    _usedNames[baseName] = 1;
                    return baseName;
                }
                n++;
                _usedNames[baseName] = n;
                return baseName + "_" + n.ToString(CultureInfo.InvariantCulture);
            }

            /// <summary>
            /// Create the MethodDef and its signature, without a body. Split from the body build so
            /// the method can be registered before decoding starts — see the class remarks.
            ///
            /// MethodSig.CreateStatic is correct and not an oversight: DynamicMethod's constructors
            /// hard-code MethodAttributes.Public | MethodAttributes.Static, so a DynamicMethod is
            /// always static and has no instance form.
            /// </summary>
            internal MethodDefUser CreateMethodShell(MethodData d, string baseName, bool isRoot)
            {
                TypeSig retSig = d.ReturnType != null
                    ? Importer.ImportAsTypeSig(d.ReturnType)
                    : Module.CorLibTypes.Void;

                Type[] pars = d.ParamTypes ?? new Type[0];
                var parSigs = new TypeSig[pars.Length];
                for (int i = 0; i < pars.Length; i++)
                    parSigs[i] = Importer.ImportAsTypeSig(pars[i] ?? typeof(object));

                var msig = MethodSig.CreateStatic(retSig, parSigs);

                // Nested methods are private so the entry point stands out in dnSpy's tree; the
                // difference is cosmetic but free — except on the execution path, where
                // Delegate.CreateDelegate has to reach them from outside the assembly.
                MethodAttributes access = (isRoot || ForExecution)
                    ? MethodAttributes.Public : MethodAttributes.Private;

                var method = new MethodDefUser(UniqueName(baseName), msig,
                    MethodImplAttributes.IL | MethodImplAttributes.Managed,
                    access | MethodAttributes.Static | MethodAttributes.HideBySig);

                Container.Methods.Add(method);
                AddParamDefs(method, d.ParamNames, pars.Length);
                return method;
            }

            /// <summary>
            /// Attach parameter names. ParamDef sequence numbers are 1-based (0 is the return
            /// value), and a ParamDef is only worth emitting when there is actually a name to put
            /// in it — an empty one just adds a metadata row and still shows as A_0.
            /// </summary>
            private static void AddParamDefs(MethodDefUser method, string[] names, int paramCount)
            {
                if (names == null || names.Length == 0)
                    return;

                int n = Math.Min(names.Length, paramCount);
                for (int i = 0; i < n; i++)
                {
                    string name = names[i];
                    if (string.IsNullOrEmpty(name))
                        continue;
                    method.ParamDefs.Add(new ParamDefUser(name, (ushort)(i + 1)));
                }
            }

            /// <summary>
            /// Map a nested DynamicMethod to a MethodDef in this module, expanding it on first
            /// sight. Throws only when the nested method's signature cannot be determined, since
            /// without it the caller's call site is unbuildable.
            /// </summary>
            internal MethodDefUser GetOrCreateNested(object dynamicMethod)
            {
                MethodDefUser existing;
                if (_nested.TryGetValue(dynamicMethod, out existing))
                    return existing;

                string rawName = NestedName(dynamicMethod);

                MethodData nested;
                try
                {
                    nested = Dumper.ExtractMethodData(dynamicMethod);
                }
                catch (Exception ex)
                {
                    // No signature, so no correct call site. This is the one genuinely fatal case.
                    throw new RebuildUnsupportedException(
                        "nested DynamicMethod '" + rawName + "' could not be extracted: " + ex.Message);
                }
                if (nested == null)
                    throw new RebuildUnsupportedException(
                        "nested DynamicMethod '" + rawName + "' produced no data");

                MethodDefUser method = CreateMethodShell(nested, rawName, isRoot: false);
                _nested[dynamicMethod] = method;   // register BEFORE decoding: terminates recursion
                _nestedCount++;

                if (nested.Warnings != null)
                {
                    foreach (string w in nested.Warnings)
                        Warnings.Add("[nested " + method.Name + "] " + w);
                }

                string stubReason = null;
                if (_depth >= MaxDepth)
                    stubReason = "nesting depth limit of " + MaxDepth + " reached";
                else if (_nestedCount > MaxNestedMethods)
                    stubReason = "limit of " + MaxNestedMethods + " nested methods reached";
                else if (nested.IL == null)
                    stubReason = "no IL available (was it ever emitted?)";

                if (stubReason == null)
                {
                    _depth++;
                    try
                    {
                        BuildMethodBody(this, nested, method);
                    }
                    catch (Exception ex)
                    {
                        stubReason = ex.Message;
                    }
                    finally
                    {
                        _depth--;
                    }
                }

                if (stubReason != null)
                    EmitStubBody(this, method, "nested DynamicMethod '" + method.Name +
                                               "' was not expanded: " + stubReason);

                return method;
            }

            private static string NestedName(object dynamicMethod)
            {
                string name = null;
                try { name = ReflectionUtil.InvokeMethod(dynamicMethod, "get_Name") as string; }
                catch { }
                return MakeIdentifier(string.IsNullOrEmpty(name) ? "nested" : name) + "__nested";
            }
        }

        /// <summary>
        /// Replace a method's body with <c>throw new NotSupportedException(reason)</c>.
        ///
        /// The signature is real, so callers still verify and decompile correctly; only this one
        /// method's contents are missing, and the exception message says so right in the decompiled
        /// source rather than only in the warnings block.
        /// </summary>
        private static void EmitStubBody(RebuildContext ctx, MethodDefUser method, string reason)
        {
            ctx.Warnings.Add(reason);

            var body = new CilBody();
            method.Body = body;

            try
            {
                ConstructorInfo ctor = typeof(NotSupportedException)
                    .GetConstructor(new Type[] { typeof(string) });
                if (ctor == null)
                    throw new InvalidOperationException();

                // Cast to MethodBase and set Operand separately: both are shapes this file already
                // relies on elsewhere, which matters more than brevity for code that has to be
                // right the first time.
                IMethod ctorRef = ctx.Importer.Import((MethodBase)ctor);

                var ldstr = new Instruction(OpCodes.Ldstr);
                ldstr.Operand = reason;
                var newobj = new Instruction(OpCodes.Newobj);
                newobj.Operand = ctorRef;

                body.Instructions.Add(ldstr);
                body.Instructions.Add(newobj);
                body.Instructions.Add(new Instruction(OpCodes.Throw));
            }
            catch
            {
                // Importing the ctor failed for some reason; `throw null` is still valid IL and
                // still terminates every path, which is all the body has to do.
                body.Instructions.Clear();
                body.Instructions.Add(new Instruction(OpCodes.Ldnull));
                body.Instructions.Add(new Instruction(OpCodes.Throw));
            }

            // The stub's own stack depth is trivially 8; be explicit about it for the same reason
            // the real bodies are (see BuildMethodBody, fix H).
            body.KeepOldMaxStack = true;
            body.MaxStack = 8;
            body.UpdateInstructionOffsets();
        }

        /// <summary>
        /// Put the warning list where the analyst will actually see it: as public const string
        /// fields on the container type, which dnSpy renders at the top of the decompiled class.
        ///
        /// This exists because every other channel is invisible on the success path. The IL text
        /// dump is only produced when the rebuild FAILS, so on a successful rebuild the user gets a
        /// clean-looking assembly with no hint that, say, two exception handlers were dropped or a
        /// catch type was downgraded. For malware analysis "this code has no cleanup logic" and
        /// "the cleanup logic was eaten by the tool" are opposite conclusions, and the tool must
        /// not be the reason you reach the wrong one.
        /// </summary>
        private static void EmitWarnings(TypeDefUser container, ModuleDef mod, List<string> warnings)
        {
            if (warnings == null || warnings.Count == 0)
                return;

            const FieldAttributes attrs = FieldAttributes.Public | FieldAttributes.Static |
                                          FieldAttributes.Literal | FieldAttributes.HasDefault;

            var banner = new FieldDefUser("__DynamicMethodInspector_WARNINGS",
                new FieldSig(mod.CorLibTypes.String), attrs)
            {
                Constant = new ConstantUser(
                    "This method was rebuilt with " + warnings.Count +
                    " warning(s). The rebuilt IL is NOT a faithful reproduction; see below.",
                    ElementType.String),
            };
            container.Fields.Add(banner);

            for (int i = 0; i < warnings.Count; i++)
            {
                var f = new FieldDefUser(
                    "__Warning_" + i.ToString(CultureInfo.InvariantCulture),
                    new FieldSig(mod.CorLibTypes.String), attrs)
                {
                    Constant = new ConstantUser(warnings[i] ?? string.Empty, ElementType.String),
                };
                container.Fields.Add(f);
            }
        }

        /// <summary>
        /// Point every foreign corlib reference at <paramref name="corLibRef"/>'s identity.
        ///
        /// dnlib's reflection Importer names each AssemblyRef after the assembly the live Type
        /// actually came from. On .NET Core / .NET 5+ that is System.Private.CoreLib for almost
        /// everything (String, StringBuilder, List`1, ...), which dnSpy cannot resolve to a
        /// reference assembly — so the rebuilt module opens with unresolved types and the
        /// decompiled C# degrades.
        ///
        /// v2.4 changes three things here:
        ///   * the target identity comes from CreateCorLibRef rather than being hard-coded to
        ///     System.Runtime 4.0.0.0, which was below dnSpy's .NET-Core detection threshold
        ///     (see CreateCorLibRef);
        ///   * any leftover `mscorlib 2.0.0.0` — the ref dnlib's own ModuleDefUser mints — is
        ///     rewritten too, so the module carries ONE corlib reference rather than two;
        ///   * the walk also covers field signatures and type base types, which v2.3 missed
        ///     entirely even though the container's base type is System.Object.
        ///
        /// We collect the refs by walking the structures we built ourselves rather than calling
        /// ModuleDef.GetAssemblyRefs(), which reads the metadata table and is therefore only
        /// meaningful for a module loaded from disk, not for the ModuleDefUser we just created.
        /// </summary>
        private static void RemapCoreLibReferences(ModuleDef mod, AssemblyRef corLibRef)
        {
            try
            {
                var refs = new List<AssemblyRef>();
                var seen = new HashSet<object>();

                foreach (TypeDef td in mod.Types)
                {
                    CollectTypeDefOrRef(td.BaseType, refs, seen);

                    foreach (FieldDef fd in td.Fields)
                    {
                        FieldSig fsig = fd.FieldSig;
                        if (fsig != null)
                            CollectSig(fsig.Type, refs, seen);
                    }

                    foreach (MethodDef md in td.Methods)
                    {
                        CollectSig(md.MethodSig, refs, seen);
                        CilBody b = md.Body;
                        if (b == null) continue;
                        foreach (Local loc in b.Variables)
                            CollectSig(loc.Type, refs, seen);
                        foreach (Instruction ins in b.Instructions)
                            CollectOperand(ins.Operand, refs, seen);
                        foreach (ExceptionHandler eh in b.ExceptionHandlers)
                            CollectTypeDefOrRef(eh.CatchType, refs, seen);
                    }
                }

                foreach (AssemblyRef ar in refs)
                {
                    if (ar == null || UTF8String.IsNull(ar.Name))
                        continue;
                    if (ReferenceEquals(ar, corLibRef))
                        continue;
                    if (!IsForeignCoreLib(ar))
                        continue;
                    ar.Name = corLibRef.Name;
                    ar.Version = corLibRef.Version;
                    ar.PublicKeyOrToken = corLibRef.PublicKeyOrToken;
                    ar.Culture = corLibRef.Culture;
                    ar.Attributes = corLibRef.Attributes;
                }
            }
            catch { /* cosmetic only — never fail the rebuild over this */ }
        }

        private static bool IsForeignCoreLib(AssemblyRef ar)
        {
            string n = ar.Name.String;
            if (n == "System.Private.CoreLib")
                return true;
            // dnlib's ModuleDefUser mints `mscorlib 2.0.0.0` for its CorLibTypes; on .NET Framework
            // the Importer mints `mscorlib 4.0.0.0`. Fold any mscorlib onto the chosen identity.
            if (n == "mscorlib")
                return true;
            if (n == "System.Runtime")
                return true;
            return false;
        }

        private static void CollectOperand(object operand, List<AssemblyRef> refs, HashSet<object> seen)
        {
            if (operand == null) return;

            var ts = operand as TypeSpec;
            if (ts != null) { CollectSig(ts.TypeSig, refs, seen); return; }

            var tdr = operand as ITypeDefOrRef;
            if (tdr != null) { CollectTypeDefOrRef(tdr, refs, seen); return; }

            var ms = operand as MethodSpec;
            if (ms != null)
            {
                CollectOperand(ms.Method, refs, seen);
                var gim = ms.GenericInstMethodSig;
                if (gim != null)
                    foreach (TypeSig g in gim.GenericArguments)
                        CollectSig(g, refs, seen);
                return;
            }

            var mr = operand as MemberRef;
            if (mr != null)
            {
                CollectOperand(mr.Class as ITypeDefOrRef, refs, seen);
                CollectSig(mr.MethodSig, refs, seen);
                FieldSig fs = mr.FieldSig;
                if (fs != null)
                    CollectSig(fs.Type, refs, seen);
                return;
            }

            // calli: the operand IS a standalone signature.
            var sig = operand as MethodSig;
            if (sig != null) { CollectSig(sig, refs, seen); return; }
        }

        private static void CollectSig(MethodSig sig, List<AssemblyRef> refs, HashSet<object> seen)
        {
            if (sig == null) return;
            CollectSig(sig.RetType, refs, seen);
            foreach (TypeSig p in sig.Params)
                CollectSig(p, refs, seen);
            IList<TypeSig> after = sig.ParamsAfterSentinel;
            if (after != null)
                foreach (TypeSig p in after)
                    CollectSig(p, refs, seen);
        }

        private static void CollectSig(TypeSig sig, List<AssemblyRef> refs, HashSet<object> seen)
        {
            while (sig != null)
            {
                if (!seen.Add(sig)) return;

                var gis = sig as GenericInstSig;
                if (gis != null)
                {
                    CollectSig(gis.GenericType, refs, seen);
                    foreach (TypeSig g in gis.GenericArguments)
                        CollectSig(g, refs, seen);
                    return;
                }

                var mod = sig as ModifierSig;
                if (mod != null)
                {
                    CollectTypeDefOrRef(mod.Modifier, refs, seen);
                    sig = mod.Next;
                    continue;
                }

                var tdrs = sig as TypeDefOrRefSig;
                if (tdrs != null)
                {
                    CollectTypeDefOrRef(tdrs.TypeDefOrRef, refs, seen);
                    return;
                }

                var nls = sig as NonLeafSig;
                if (nls == null) return;
                sig = nls.Next;
            }
        }

        private static void CollectTypeDefOrRef(ITypeDefOrRef tdr, List<AssemblyRef> refs, HashSet<object> seen)
        {
            if (tdr == null || !seen.Add(tdr)) return;

            var spec = tdr as TypeSpec;
            if (spec != null) { CollectSig(spec.TypeSig, refs, seen); return; }

            var tr = tdr as TypeRef;
            if (tr == null) return;

            IResolutionScope scope = tr.ResolutionScope;
            var ar = scope as AssemblyRef;
            if (ar != null) { refs.Add(ar); return; }

            var enclosing = scope as TypeRef;   // nested type: scope is the declaring TypeRef
            if (enclosing != null)
                CollectTypeDefOrRef(enclosing, refs, seen);
        }

        // ---------------------------------------------------------------- locals
        private static List<Local> BuildLocals(MethodData d, Importer importer, CilBody body,
                                               DynamicScopeResolver scope, List<string> warnings)
        {
            var list = new List<Local>();
            // v2.4 (fix A): pass the warning list so a slot that decodes but does not RESOLVE is
            // reported individually, exactly as ImportSlot already reports call-site slots.
            SigDecoder.SigSlot[] slots = SigDecoder.DecodeLocalSlots(d.LocalSig, scope, warnings);
            if (slots == null)
            {
                if (d.LocalSig != null && d.LocalSig.Length != 0)
                    warnings.Add("the local variable signature could not be decoded; locals were " +
                                 "synthesised as System.Object and their real types are lost");
                slots = new SigDecoder.SigSlot[0];
            }

            foreach (SigDecoder.SigSlot slot in slots)
            {
                TypeSig sig;
                try { sig = importer.ImportAsTypeSig(slot.ClrType ?? typeof(object)); }
                catch { sig = importer.ImportAsTypeSig(typeof(object)); }

                sig = ApplyModifiers(importer, sig, slot.Mods, warnings, "local variable");

                // Pinned is a property of the SLOT, not of the type, and dnlib expresses it by
                // wrapping the slot's signature. dnSpy's decompiler needs it to reconstruct C#
                // `fixed` statements; without it, fixed blocks come out as raw pointer arithmetic.
                //
                // Outermost, i.e. outside the custom modifiers. ECMA-335 II.23.2.6 lets Constraint
                // and CustomMod interleave freely, so PINNED CMOD... Type is a legal encoding.
                if (slot.Pinned && sig != null)
                    sig = new PinnedSig(sig);

                var local = new Local(sig);
                body.Variables.Add(local);
                list.Add(local);
            }
            return list;
        }

        /// <summary>
        /// Ldloc_0..3 / Stloc_0..3 carry OperandType.InlineNone, so they never reach
        /// SetVarOperand and never trigger its "pad with object" path. If the local signature
        /// failed to decode we would emit a body that reads locals which were never declared —
        /// invalid IL that dnSpy decompiles to garbage rather than rejecting. Declare whatever the
        /// macro forms imply.
        /// </summary>
        private static void EnsureLocalsForMacroForms(List<Instruction> instrs, CilBody body,
                                                      List<Local> locals, ModuleDef mod)
        {
            int max = -1;
            foreach (Instruction ins in instrs)
            {
                int idx;
                switch (ins.OpCode.Code)
                {
                    case Code.Ldloc_0: case Code.Stloc_0: idx = 0; break;
                    case Code.Ldloc_1: case Code.Stloc_1: idx = 1; break;
                    case Code.Ldloc_2: case Code.Stloc_2: idx = 2; break;
                    case Code.Ldloc_3: case Code.Stloc_3: idx = 3; break;
                    default: continue;
                }
                if (idx > max) max = idx;
            }

            while (locals.Count <= max)
            {
                var extra = new Local(mod.CorLibTypes.Object);
                body.Variables.Add(extra);
                locals.Add(extra);
            }
        }

        // ---------------------------------------------------------------- IL decode
        private static void DecodeIL(
            RebuildContext ctx, byte[] il, DynamicScopeResolver scope, MethodDefUser method,
            List<Local> locals,
            List<Instruction> instrs, Dictionary<uint, Instruction> offsetToInstr,
            List<BranchFixup> fixups)
        {
            int pos = 0;
            while (pos < il.Length)
            {
                uint instrOffset = (uint)pos;
                OpCode op = ReadOpCode(il, ref pos);
                if (op == null)
                    throw new RebuildUnsupportedException(
                        "unknown opcode 0x" + il[instrOffset].ToString("X2") + " at IL_" + instrOffset.ToString("X4"));

                var instr = new Instruction(op);
                int target;

                switch (op.OperandType)
                {
                    case OperandType.InlineNone:
                        break;

                    case OperandType.ShortInlineI:
                        if (op.Code == Code.Ldc_I4_S)
                            instr.Operand = (sbyte)ReadS1(il, ref pos);
                        else
                            instr.Operand = (byte)ReadU1(il, ref pos); // e.g. unaligned. prefix arg
                        break;

                    case OperandType.InlineI:
                        instr.Operand = ReadI4(il, ref pos);
                        break;

                    case OperandType.InlineI8:
                        instr.Operand = ReadI8(il, ref pos);
                        break;

                    case OperandType.ShortInlineR:
                        instr.Operand = ReadR4(il, ref pos);
                        break;

                    case OperandType.InlineR:
                        instr.Operand = ReadR8(il, ref pos);
                        break;

                    case OperandType.InlineString:
                        {
                            int tok = ReadI4(il, ref pos);
                            object m = scope.ResolveMember(tok);
                            if (!(m is string))
                                throw new RebuildUnsupportedException(
                                    "ldstr token 0x" + tok.ToString("X8") + " did not resolve to a string");
                            instr.Operand = (string)m;
                            break;
                        }

                    case OperandType.InlineType:
                        {
                            int tok = ReadI4(il, ref pos);
                            instr.Operand = ImportType(scope, ctx.Importer, tok);
                            break;
                        }

                    case OperandType.InlineMethod:
                        {
                            int tok = ReadI4(il, ref pos);
                            instr.Operand = ImportMethod(ctx, scope, tok, op, instrOffset);
                            break;
                        }

                    case OperandType.InlineField:
                        {
                            int tok = ReadI4(il, ref pos);
                            instr.Operand = ImportField(scope, ctx.Importer, tok);
                            break;
                        }

                    case OperandType.InlineTok:
                        {
                            int tok = ReadI4(il, ref pos);
                            instr.Operand = ImportTok(ctx, scope, tok, instrOffset);
                            break;
                        }

                    case OperandType.InlineSig:
                        {
                            int tok = ReadI4(il, ref pos);
                            instr.Operand = ImportCallSite(ctx, scope, tok);
                            break;
                        }

                    case OperandType.InlineBrTarget:
                        target = ReadI4(il, ref pos);
                        fixups.Add(BranchFixup.Br(instr, instrOffset, (uint)((long)pos + target)));
                        break;

                    case OperandType.ShortInlineBrTarget:
                        target = ReadS1(il, ref pos);
                        fixups.Add(BranchFixup.Br(instr, instrOffset, (uint)((long)pos + target)));
                        break;

                    case OperandType.InlineSwitch:
                        {
                            int n = ReadI4(il, ref pos);

                            // ---------------------------------------------------------- v2.4 (fix C)
                            // Validate BEFORE allocating. v2.3 wrote `new int[n]` and left the
                            // bounds check to the first ReadI4 inside the loop, so a malformed or
                            // hostile operand (0x7FFFFFFF is two bytes of work for an obfuscator)
                            // asked for gigabytes first and only then discovered the stream had
                            // ended. This code runs INSIDE the process under analysis, so the
                            // OutOfMemoryException lands on the target, not on us.
                            if (n < 0 || (long)n * 4L > (long)(il.Length - pos))
                            {
                                throw new RebuildUnsupportedException(
                                    "the switch at IL_" + Hex4(instrOffset) + " declares " +
                                    n.ToString(CultureInfo.InvariantCulture) + " case(s) but only " +
                                    (il.Length - pos).ToString(CultureInfo.InvariantCulture) +
                                    " byte(s) of IL remain");
                            }

                            var deltas = new int[n];
                            for (int i = 0; i < n; i++) deltas[i] = ReadI4(il, ref pos);
                            long baseOff = pos; // targets are relative to the instruction after the table
                            var abs = new uint[n];
                            for (int i = 0; i < n; i++) abs[i] = (uint)(baseOff + deltas[i]);
                            fixups.Add(BranchFixup.Switch(instr, instrOffset, abs));
                            break;
                        }

                    case OperandType.InlineVar:
                        {
                            int index = ReadU2(il, ref pos);
                            SetVarOperand(instr, op, index, locals, method);
                            break;
                        }

                    case OperandType.ShortInlineVar:
                        {
                            int index = ReadU1(il, ref pos);
                            SetVarOperand(instr, op, index, locals, method);
                            break;
                        }

                    default:
                        throw new RebuildUnsupportedException("unhandled operand type " + op.OperandType);
                }

                instrs.Add(instr);
                if (!offsetToInstr.ContainsKey(instrOffset))
                    offsetToInstr[instrOffset] = instr;
            }
        }

        private static void SetVarOperand(Instruction instr, OpCode op, int index,
                                          List<Local> locals, MethodDefUser method)
        {
            if (IsLocalOpcode(op))
            {
                // Locals were built from the sig; if the sig came up short, pad with object.
                while (locals.Count <= index)
                {
                    var extra = new Local(method.Module.CorLibTypes.Object);
                    method.Body.Variables.Add(extra);
                    locals.Add(extra);
                }
                instr.Operand = locals[index];
            }
            else // arg opcode
            {
                if (index >= 0 && index < method.Parameters.Count)
                    instr.Operand = method.Parameters[index];
                else
                    throw new RebuildUnsupportedException(
                        "argument index " + index + " is out of range (method has " +
                        method.Parameters.Count + " parameters)");
            }
        }

        private static bool IsLocalOpcode(OpCode op)
        {
            switch (op.Code)
            {
                case Code.Ldloc:
                case Code.Ldloc_S:
                case Code.Ldloca:
                case Code.Ldloca_S:
                case Code.Stloc:
                case Code.Stloc_S:
                    return true;
                default:
                    return false; // Ldarg/Ldarga/Starg (+ _S)
            }
        }

        // ---------------------------------------------------------------- token import
        // Instruction.Operand is 'object'; returning object keeps us clear of dnlib interface
        // hierarchy differences between versions.
        private static object ImportType(DynamicScopeResolver scope, Importer importer, int tok)
        {
            object m = scope.ResolveMember(tok);
            if (m is Type) return importer.Import((Type)m);
            throw new RebuildUnsupportedException(Describe("type", tok, m));
        }

        private static object ImportMethod(RebuildContext ctx, DynamicScopeResolver scope, int tok,
                                           OpCode op, uint instrOffset)
        {
            Importer importer = ctx.Importer;
            object m = scope.ResolveMember(tok);
            // A nested DynamicMethod has no metadata to import, but we are in the process that owns
            // it, so rebuild it as a sibling method and call that instead.
            if (ReflectionUtil.IsType(m, "System.Reflection.Emit.DynamicMethod"))
            {
                MethodDefUser nested = ctx.GetOrCreateNested(m);

                // ---------------------------------------------------------------- v2.4 (fix 5)
                // call / callvirt / newobj against the rebuilt sibling is FAITHFUL: the original
                // transferred control to that dynamic method and so does the rebuild. ldftn /
                // ldvirtftn / jmp are not — the original produced a function pointer to a
                // DynamicMethod, the rebuild produces one to a real MethodDef, and anything the
                // program then did with that pointer (compare it, cache it, hand it to a delegate
                // ctor) now refers to a different entity. Say so, exactly as every other
                // approximation in this file does.
                if (op.Code == Code.Ldftn || op.Code == Code.Ldvirtftn || op.Code == Code.Jmp)
                {
                    ctx.Warnings.Add(op.Name + " at IL_" + Hex4(instrOffset) +
                                     " referenced the nested DynamicMethod now rebuilt as '" +
                                     nested.Name + "'. The original produced a pointer to a " +
                                     "DynamicMethod that has no metadata token; pointing at the " +
                                     "rebuilt sibling names the right code but is NOT the same " +
                                     "function pointer");
                }
                return nested;
            }
            var varArg = m as VarArgCallSite;
            if (varArg != null)
                return ImportVarArgCallSite(ctx, scope, varArg);
            var bad = m as UnsupportedCallSite;
            if (bad != null)
                throw new RebuildUnsupportedException(bad.Reason);
            if (m is MethodBase) return importer.Import((MethodBase)m);
            throw new RebuildUnsupportedException(Describe("method", tok, m));
        }

        /// <summary>
        /// Rebuild a vararg call site as a MemberRef carrying the full call-site signature.
        ///
        /// This is how varargs work in metadata: the call instruction does not point at the method
        /// definition but at a MemberRef whose signature names the fixed parameters, a sentinel,
        /// and then the actual variable arguments of THIS call. Two calls to the same vararg method
        /// with different optional arguments are two different MemberRefs.
        ///
        /// The whole signature — including HASTHIS and the fixed parameters — comes from the blob,
        /// so only the name and declaring type are taken from the MethodBase. That also means the
        /// instance/static distinction is handled correctly without inspecting the method.
        /// </summary>
        private static object ImportVarArgCallSite(RebuildContext ctx, DynamicScopeResolver scope,
                                                   VarArgCallSite site)
        {
            if (site.Method == null)
            {
                // EmitCall against a DynamicMethod target. A DynamicMethod is always
                // CallingConventions.Standard (its constructor rejects anything else), so this
                // combination should not arise; refuse rather than invent a call site for it.
                throw new RebuildUnsupportedException(
                    "vararg call site whose target is itself a DynamicMethod");
            }

            SigDecoder.MethodSigInfo info = SigDecoder.DecodeMethodSig(site.Signature, scope);
            if (info == null)
                throw new RebuildUnsupportedException(
                    "the vararg call-site signature could not be decoded");
            ReportSigNotes(ctx, info, "vararg call site");

            if (info.SentinelIndex < 0)
            {
                // No sentinel means this is not really a vararg call site after all; a plain import
                // is both simpler and more accurate than a hand-built MemberRef.
                ctx.Warnings.Add("a vararg call site to " + site.Method.Name +
                                 " carried no sentinel and was imported as an ordinary call");
                return ctx.Importer.Import(site.Method);
            }

            MethodSig msig = BuildMethodSig(ctx, info, "vararg call site");

            Type declaring = site.Method.DeclaringType;
            if (declaring == null)
                throw new RebuildUnsupportedException(
                    "vararg call site to a method with no declaring type");

            ITypeDefOrRef declRef;
            try { declRef = ctx.Importer.Import(declaring); }
            catch (Exception ex)
            {
                throw new RebuildUnsupportedException(
                    "the declaring type of a vararg call site could not be imported: " + ex.Message);
            }

            return new MemberRefUser(ctx.Module, site.Method.Name, msig, declRef);
        }

        /// <summary>
        /// Rebuild a <c>calli</c> call site from its standalone signature blob.
        ///
        /// The IL for calli is already faithful — only the signature it points at needs
        /// reconstructing, and the blob is sitting in the DynamicScope as a byte[]. Before v2.2
        /// this threw and dropped the whole method to a text dump, which is a real loss because
        /// calli against a computed function pointer is a standard way for obfuscators to hide a
        /// call target: the IL text dump shows the calli but not what it calls.
        ///
        /// If the blob will not decode we throw rather than guess. A calli emitted against an
        /// invented signature would decompile to something plausible and untrue, which is worse
        /// than falling back to the text dump.
        /// </summary>
        private static object ImportCallSite(RebuildContext ctx, DynamicScopeResolver scope, int tok)
        {
            object m = scope.ResolveMember(tok);
            var blob = m as byte[];
            if (blob == null)
                throw new RebuildUnsupportedException(
                    "calli token 0x" + tok.ToString("X8", CultureInfo.InvariantCulture) +
                    " did not resolve to a standalone signature" +
                    (m == null ? "" : " (got " + m.GetType().Name + ")"));

            SigDecoder.MethodSigInfo info = SigDecoder.DecodeMethodSig(blob, scope);
            if (info == null)
                throw new RebuildUnsupportedException(
                    "the calli standalone signature could not be decoded");
            ReportSigNotes(ctx, info, "calli");

            return BuildMethodSig(ctx, info, "calli");
        }

        /// <summary>v2.4: surface the decoder's own notes (dropped nested modifiers, ...).</summary>
        private static void ReportSigNotes(RebuildContext ctx, SigDecoder.MethodSigInfo info, string what)
        {
            if (info.Notes == null) return;
            foreach (string n in info.Notes)
                ctx.Warnings.Add(what + " signature: " + n);
        }

        /// <summary>
        /// Turn a decoded signature blob into a dnlib MethodSig. Shared by <c>calli</c> (where the
        /// sig IS the operand) and by vararg call sites (where it becomes a MemberRef's signature).
        ///
        /// dnlib's CallingConvention enum mirrors the signature's first byte exactly
        /// (Default/C/StdCall/ThisCall/FastCall/VarArg in the low nibble, Generic/HasThis/
        /// ExplicitThis as flags above it), so the byte carries over directly. ReservedByCLR (0x80)
        /// is masked off: never meaningful here, and a corrupt blob should not be able to set it.
        /// </summary>
        private static MethodSig BuildMethodSig(RebuildContext ctx, SigDecoder.MethodSigInfo info,
                                                string what)
        {
            var callConv = (CallingConvention)(info.CallConv & 0x7F);
            var msig = new MethodSig(callConv, info.GenParamCount);

            msig.RetType = ImportSlot(ctx, info.ReturnSlot, true, what);

            SigDecoder.SigSlot[] pars = info.ParamSlots ?? new SigDecoder.SigSlot[0];
            int sentinel = info.SentinelIndex;

            for (int i = 0; i < pars.Length; i++)
            {
                TypeSig sig = ImportSlot(ctx, pars[i], false, what);
                if (sentinel >= 0 && i >= sentinel)
                {
                    // dnlib keeps the varargs in a separate list; Params holds only the fixed ones.
                    if (msig.ParamsAfterSentinel == null)
                        msig.ParamsAfterSentinel = new List<TypeSig>();
                    msig.ParamsAfterSentinel.Add(sig);
                }
                else
                {
                    msig.Params.Add(sig);
                }
            }

            return msig;
        }

        /// <summary>
        /// Import one signature slot, substituting a placeholder for a type the decoder could not
        /// resolve. Unlike the signature as a whole, ONE unresolvable slot does not justify
        /// abandoning the method — but it does justify a warning, because the resulting signature
        /// no longer matches the original exactly.
        /// </summary>
        private static TypeSig ImportSlot(RebuildContext ctx, SigDecoder.SigSlot slot,
                                          bool isReturn, string what)
        {
            TypeSig sig = null;
            if (slot.ClrType != null)
            {
                try { sig = ctx.Importer.ImportAsTypeSig(slot.ClrType); }
                catch { sig = null; }
            }

            if (sig == null)
            {
                ctx.Warnings.Add("a " + what + " signature " +
                                 (isReturn ? "return type" : "parameter type") +
                                 " ('" + (slot.Text ?? "<unknown>") + "')" +
                                 " could not be resolved and was replaced with " +
                                 (isReturn ? "System.Void" : "System.Object") +
                                 "; the signature is NOT exact");
                sig = isReturn ? ctx.Module.CorLibTypes.Void
                               : (TypeSig)ctx.Module.CorLibTypes.Object;
            }

            return ApplyModifiers(ctx.Importer, sig, slot.Mods, ctx.Warnings, what + " signature");
        }

        /// <summary>
        /// Wrap a type signature in its custom modifiers.
        ///
        /// Order is the point. In a blob the modifiers precede the type, so
        /// <c>CMOD_REQD A, CMOD_OPT B, I4</c> is <c>CModReqdSig(A, CModOptSig(B, Int32))</c> — the
        /// FIRST modifier ends up outermost. Building that means wrapping from the last recorded
        /// modifier back to the first, hence the reverse loop.
        ///
        /// Dropping modifiers silently would be a real loss: <c>modreq(IsVolatile)</c> is how a
        /// volatile slot is marked, so losing it turns volatile access into ordinary access in the
        /// decompiled output with nothing to show for it.
        /// </summary>
        private static TypeSig ApplyModifiers(Importer importer, TypeSig sig,
                                              SigDecoder.CModEntry[] mods, List<string> warnings,
                                              string what)
        {
            if (sig == null || mods == null || mods.Length == 0)
                return sig;

            for (int i = mods.Length - 1; i >= 0; i--)
            {
                Type modType = mods[i].ModifierType;
                if (modType == null)
                {
                    warnings.Add("a " + what + " carried an unresolvable " +
                                 (mods[i].Required ? "modreq" : "modopt") +
                                 " which was dropped");
                    continue;
                }

                try
                {
                    ITypeDefOrRef m = importer.Import(modType);
                    sig = mods[i].Required ? (TypeSig)new CModReqdSig(m, sig)
                                           : new CModOptSig(m, sig);
                }
                catch (Exception ex)
                {
                    warnings.Add("a " + what + " custom modifier could not be imported and was " +
                                 "dropped: " + ex.Message);
                }
            }
            return sig;
        }

        private static object ImportField(DynamicScopeResolver scope, Importer importer, int tok)
        {
            object m = scope.ResolveMember(tok);
            if (m is FieldInfo) return importer.Import((FieldInfo)m);
            throw new RebuildUnsupportedException(Describe("field", tok, m));
        }

        private static object ImportTok(RebuildContext ctx, DynamicScopeResolver scope, int tok,
                                        uint instrOffset)
        {
            Importer importer = ctx.Importer;
            object m = scope.ResolveMember(tok);
            if (m is Type) return importer.Import((Type)m);

            // ldtoken of a nested DynamicMethod: the original loads a handle to the dynamic method
            // itself, which has no token. Pointing at the rebuilt sibling is an approximation, but
            // it names the right code and keeps the rest of the method rebuildable.
            //
            // v2.4 (fix 5): SAY SO. The comment above admitted the approximation, but no warning
            // was raised — while the code directly beneath it warns about every substituted catch
            // type and every dropped EH clause, and ImportSlot / ApplyModifiers warn about every
            // downgraded signature slot. One file, one standard.
            if (ReflectionUtil.IsType(m, "System.Reflection.Emit.DynamicMethod"))
            {
                MethodDefUser nested = ctx.GetOrCreateNested(m);
                ctx.Warnings.Add("ldtoken at IL_" + Hex4(instrOffset) +
                                 " loaded a handle to a nested DynamicMethod, which has no " +
                                 "metadata token; it now points at the rebuilt sibling '" +
                                 nested.Name + "'. The code is the right code, but the RuntimeMethodHandle " +
                                 "is NOT the original one");
                return nested;
            }

            if (m is MethodBase) return importer.Import((MethodBase)m);
            if (m is FieldInfo) return importer.Import((FieldInfo)m);
            throw new RebuildUnsupportedException(Describe("ldtoken", tok, m));
        }

        private static string Describe(string what, int tok, object resolved)
        {
            return what + " token 0x" + tok.ToString("X8") + " unresolved" +
                   (resolved == null ? "" : " (got " + resolved.GetType().Name + ")");
        }

        // ---------------------------------------------------------------- exception handlers
        private static void BuildExceptionHandlers(MethodData d, DynamicScopeResolver scope,
                                                   Importer importer, CilBody body,
                                                   Dictionary<uint, Instruction> offsetToInstr,
                                                   List<string> warnings, int codeSize)
        {
            if (d.Clauses == null || d.Clauses.Count == 0) return;

            int index = -1;
            foreach (EhClause c in d.Clauses)
            {
                index++;
                try
                {
                    // __ExceptionInfo uses -1 as "not filled in yet" (an ILGenerator on which
                    // Done() was never called). Casting that to uint gives 0xFFFFFFFF, InstrAt
                    // finds nothing, and dnlib reads a null end-instruction as "end of method" —
                    // which would silently stretch the try or handler block to the end of the
                    // method instead of failing.
                    if (c.TryStart < 0 || c.TryEnd < 0 || c.HandlerStart < 0 || c.HandlerEnd < 0 ||
                        (c.Kind == EhClause.KindFilter && c.FilterStart < 0))
                    {
                        warnings.Add("EH clause #" + index + " (" + KindName(c.Kind) +
                                     ") has negative offsets and was dropped; the method may be " +
                                     "missing a try/catch/finally block");
                        continue;
                    }

                    // ---------------------------------------------------------- v2.4 (fix E)
                    //
                    // dnlib writes EH endpoints through MethodBodyWriter.GetOffset2, which maps a
                    // null instruction to the END OF THE METHOD and reports nothing
                    // (dnlib 4.5.0: MethodBodyWriter.cs:228-232, used at :252-260 and :297-305).
                    // That is the right behaviour for a genuinely exclusive end offset equal to the
                    // code size — and it is exactly what makes a CORRUPT end offset dangerous:
                    // InstrAt returns null for "offset == il.Length" and for "offset lands inside
                    // an instruction" alike, so v2.3 could not tell them apart and silently
                    // stretched the try (or handler) block to the end of the method.
                    //
                    // Resolve the two ends explicitly against the code size instead.
                    bool tryEndOk, handlerEndOk;
                    Instruction tryEndInstr = ResolveEndOffset(offsetToInstr, c.TryEnd, codeSize, out tryEndOk);
                    Instruction handlerEndInstr = ResolveEndOffset(offsetToInstr, c.HandlerEnd, codeSize, out handlerEndOk);

                    if (!tryEndOk || !handlerEndOk)
                    {
                        warnings.Add("EH clause #" + index + " (" + KindName(c.Kind) + ") has a " +
                                     (tryEndOk ? "handler" : "try") + "-block end offset (IL_" +
                                     Hex4((uint)(tryEndOk ? c.HandlerEnd : c.TryEnd)) +
                                     ") that is neither an instruction boundary nor the end of the " +
                                     "method; the clause was dropped rather than silently extended " +
                                     "to the end of the method");
                        continue;
                    }

                    var eh = new ExceptionHandler(MapKind(c.Kind))
                    {
                        TryStart = InstrAt(offsetToInstr, (uint)c.TryStart),
                        TryEnd = tryEndInstr,
                        HandlerStart = InstrAt(offsetToInstr, (uint)c.HandlerStart),
                        HandlerEnd = handlerEndInstr,
                    };

                    if (c.Kind == EhClause.KindCatch)
                    {
                        Type ct = c.CatchType;
                        if (ct == null && c.CatchToken != 0)
                            ct = scope.ResolveMember(c.CatchToken) as Type;

                        if (ct != null)
                            eh.CatchType = importer.Import(ct);
                        else
                        {
                            // Silently substituting System.Exception would make the decompiled
                            // source read `catch (Exception)`, and nothing would distinguish that
                            // from a genuine catch-all. Say so.
                            eh.CatchType = importer.Import(typeof(Exception));
                            warnings.Add("EH clause #" + index + ": the catch type could not be " +
                                         "resolved (token 0x" +
                                         c.CatchToken.ToString("X8", CultureInfo.InvariantCulture) +
                                         ") and was replaced with System.Exception; the real " +
                                         "filter type is NOT System.Exception");
                        }
                    }
                    else if (c.Kind == EhClause.KindFilter)
                    {
                        eh.FilterStart = InstrAt(offsetToInstr, (uint)c.FilterStart);
                    }

                    // A clause whose try block, handler, or (for a filter) filter block we can't
                    // locate would produce an invalid method. Note that FilterStart MUST be checked
                    // too: dnlib's writer maps a null instruction to the end-of-method offset, so a
                    // missing FilterStart does not fail — it writes a filter that starts after the
                    // method, which is silently corrupt rather than obviously broken.
                    if (eh.TryStart == null || eh.HandlerStart == null ||
                        (c.Kind == EhClause.KindFilter && eh.FilterStart == null))
                    {
                        warnings.Add("EH clause #" + index + " (" + KindName(c.Kind) +
                                     ") referenced IL offsets that are not instruction boundaries " +
                                     "and was dropped; the method may be missing a " +
                                     "try/catch/finally block");
                        continue;
                    }

                    body.ExceptionHandlers.Add(eh);
                }
                catch (Exception ex)
                {
                    // Skip one malformed clause rather than losing the whole method - but never
                    // silently. See EmitWarnings for why this has to be visible in the output.
                    warnings.Add("EH clause #" + index + " (" + KindName(c.Kind) +
                                 ") could not be rebuilt and was dropped: " + ex.Message);
                }
            }
        }

        /// <summary>
        /// Resolve an EXCLUSIVE end offset. null is dnlib's encoding for "end of method", so it is
        /// only a legal answer when the offset really IS the code size; anywhere else a null means
        /// the offset is not an instruction boundary and the clause must be dropped, not silently
        /// stretched. See the call site for the dnlib references.
        /// </summary>
        private static Instruction ResolveEndOffset(Dictionary<uint, Instruction> map, int offset,
                                                    int codeSize, out bool ok)
        {
            if (offset == codeSize)
            {
                ok = true;
                return null;   // genuine end-of-method
            }
            Instruction ins = InstrAt(map, (uint)offset);
            ok = ins != null;
            return ins;
        }

        private static string KindName(int kind)
        {
            switch (kind)
            {
                case EhClause.KindFilter: return "filter";
                case EhClause.KindFinally: return "finally";
                case EhClause.KindFault: return "fault";
                default: return "catch";
            }
        }

        private static ExceptionHandlerType MapKind(int kind)
        {
            switch (kind)
            {
                case EhClause.KindFilter: return ExceptionHandlerType.Filter;
                case EhClause.KindFinally: return ExceptionHandlerType.Finally;
                case EhClause.KindFault: return ExceptionHandlerType.Fault;
                default: return ExceptionHandlerType.Catch;
            }
        }

        // ---------------------------------------------------------------- helpers
        private static Instruction InstrAt(Dictionary<uint, Instruction> map, uint offset)
        {
            Instruction ins;
            return map.TryGetValue(offset, out ins) ? ins : null;
        }

        private static string Hex4(uint v)
        {
            return v.ToString("X4", CultureInfo.InvariantCulture);
        }

        private static OpCode ReadOpCode(byte[] il, ref int pos)
        {
            byte b = il[pos++];
            if (b == 0xFE)
            {
                if (pos >= il.Length) return null;
                byte b2 = il[pos++];
                return OpCodes.TwoByteOpCodes[b2];
            }
            return OpCodes.OneByteOpCodes[b];
        }

        /// <summary>
        /// Guard every operand read. Without this a truncated IL stream, or a decode that has gone
        /// out of step with instruction boundaries, throws IndexOutOfRangeException from deep
        /// inside a reader. The caller does catch it and fall back to the text dump, so nothing
        /// crashes — but the user is told "Index was outside the bounds of the array", which says
        /// nothing about what actually went wrong. Failing here names the offset instead.
        /// </summary>
        private static void Need(byte[] il, int pos, int count)
        {
            if (pos < 0 || count < 0 || pos + count > il.Length)
                throw new RebuildUnsupportedException(
                    "the IL stream ends in the middle of an instruction operand at IL_" +
                    (pos < 0 ? 0 : pos).ToString("X4", CultureInfo.InvariantCulture) +
                    " (needed " + count + " more byte(s), " + (il.Length - pos) + " available)");
        }

        private static byte ReadU1(byte[] il, ref int pos) { Need(il, pos, 1); return il[pos++]; }
        private static int ReadS1(byte[] il, ref int pos) { Need(il, pos, 1); return (sbyte)il[pos++]; }
        private static int ReadU2(byte[] il, ref int pos)
        {
            Need(il, pos, 2);
            int v = il[pos] | (il[pos + 1] << 8); pos += 2; return v;
        }
        private static int ReadI4(byte[] il, ref int pos)
        {
            Need(il, pos, 4);
            int v = il[pos] | (il[pos + 1] << 8) | (il[pos + 2] << 16) | (il[pos + 3] << 24);
            pos += 4; return v;
        }
        private static long ReadI8(byte[] il, ref int pos)
        {
            long lo = (uint)ReadI4(il, ref pos);
            long hi = (uint)ReadI4(il, ref pos);
            return lo | (hi << 32);
        }
        private static float ReadR4(byte[] il, ref int pos) { Need(il, pos, 4); float f = BitConverter.ToSingle(il, pos); pos += 4; return f; }
        private static double ReadR8(byte[] il, ref int pos) { Need(il, pos, 8); double v = BitConverter.ToDouble(il, pos); pos += 8; return v; }

        private static string MakeIdentifier(string s)
        {
            if (string.IsNullOrEmpty(s)) return "DynMethod";
            var chars = s.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
                if (!char.IsLetterOrDigit(chars[i]) && chars[i] != '_') chars[i] = '_';
            string r = new string(chars);
            if (!char.IsLetter(r[0]) && r[0] != '_') r = "_" + r;
            return r.Length > 80 ? r.Substring(0, 80) : r;
        }

        private sealed class BranchFixup
        {
            public Instruction Instr;
            /// <summary>IL offset of the branch/switch instruction itself, for diagnostics (v2.4).</summary>
            public uint SourceOffset;
            public uint Target;
            public uint[] SwitchTargets;
            public bool IsSwitch;

            public static BranchFixup Br(Instruction i, uint sourceOffset, uint target)
            {
                return new BranchFixup { Instr = i, SourceOffset = sourceOffset, Target = target };
            }
            public static BranchFixup Switch(Instruction i, uint sourceOffset, uint[] targets)
            {
                return new BranchFixup { Instr = i, SourceOffset = sourceOffset, SwitchTargets = targets, IsSwitch = true };
            }
        }
    }
}
