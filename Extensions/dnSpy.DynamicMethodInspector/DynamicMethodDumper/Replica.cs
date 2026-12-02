using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Threading;

namespace DynamicMethodInspector
{
    /// <summary>
    /// "A-1": build a debuggable REPLICA of a DynamicMethod, load it into the debuggee as a real
    /// in-memory assembly, and hand the analyst the means to route the program's own next call into
    /// it.
    ///
    /// ==================== WHY THIS EXISTS ====================
    ///
    /// You cannot set a breakpoint inside a live DynamicMethod. Measured, not assumed: with dnSpy
    /// (legacy ICorDebugChain::EnumerateFrames) AND with Visual Studio (ICorDebugThread3::
    /// CreateStackWalk) an executing DynamicMethod shows up as the internal stub frame
    /// CorDebugInternalFrameType.STUBFRAME_LIGHTWEIGHT_FUNCTION — "Lightweight Function". Two
    /// independent debuggers, two different stack-walking APIs, same answer: ICorDebug does not
    /// model LCG code as an IL frame. No frame means no ICorDebugFunction, no token, no IL offset,
    /// no locals, and nothing for a breakpoint to bind to.
    ///
    /// So instead of debugging the original, we make something debuggable and send execution there.
    ///
    /// ==================== WHY THE REPLICA *IS* DEBUGGABLE ====================
    ///
    /// The difference is not "it has metadata". It is what dnSpy does to a module at load time:
    ///
    ///     // dnSpy 6.6.0, dndbg/Engine/DnDebugger.cs:758-769  (LoadModule callback)
    ///     var moduleOptions = debugOptions.DebugOptionsProvider.GetModuleLoadOptions(module);
    ///     module.CorModule.EnableJITDebugging(moduleOptions.ModuleTrackJITInfo,
    ///                                         moduleOptions.ModuleAllowJitOptimizations);
    ///     module.CorModule.JITCompilerFlags = moduleOptions.JITCompilerFlags;
    ///
    ///     // Impl/DebugOptionsProviderImpl.cs:46-48, 97-101
    ///     if (module.IsDynamic || module.IsInMemory) return true;   // <- Assembly.Load(byte[])
    ///     options.JITCompilerFlags        = CORDEBUG_JIT_DISABLE_OPTIMIZATION;
    ///     options.ModuleTrackJITInfo      = true;
    ///     options.ModuleAllowJitOptimizations = false;
    ///
    /// An Assembly.Load(byte[]) module counts as a "program module", so the CLR is told to build
    /// DebuggerJitInfo (the IL-to-native map an IL breakpoint binds through) for every method it
    /// later JITs, and to skip optimization so the locals survive. A DynamicMethod never gets
    /// either — it belongs to no module's JIT policy.
    ///
    /// That is also why the breakpoint can be set BEFORE the replica has ever run: dnSpy's
    /// breakpoint is module+token+offset, bound via GetFunctionFromToken -> ILCode ->
    /// CreateBreakpoint (DnCodeBreakpoint.cs:93-106), none of which needs the method to be JITted.
    /// ICorDebug holds it pending and lands it at first compilation.
    ///
    /// The load happens inside a func-eval, and that is fine: dnSpy suppresses BREAKPOINTS while
    /// evaluating (DnDebugger.cs:1001) but still processes the LoadModule callback, so the module
    /// is registered and configured before the evaluation returns.
    ///
    /// ==================== WHAT THIS IS NOT ====================
    ///
    /// You are debugging a COPY. Its IL is byte-for-byte the original's, so what it does is what
    /// the original does — but the execution you watch is not the original call. Closure state
    /// captured by the delegate travels (see MakeDelegate's target overload); a sibling nested
    /// DynamicMethod resolves to the rebuilt sibling, not the original; and any other holder of the
    /// original delegate is unaffected by a redirect you perform on one field.
    ///
    /// Say that out loud in the UI. An analyst who thinks they are watching the original when they
    /// are watching a copy will draw wrong conclusions about timing and about state.
    /// </summary>
    public static class Replica
    {
        /// <summary>Wire-format version of the string returned by <see cref="Load"/>.</summary>
        private const string ResultVersion = "DMIR1";

        private sealed class Entry
        {
            public string Key;
            public MethodInfo Method;
            public Assembly Assembly;
            public string OriginalName;
            public Type[] ParamTypes;
            public Type ReturnType;
            public int WarningCount;
        }

        private static readonly Dictionary<string, Entry> _byKey =
            new Dictionary<string, Entry>(StringComparer.Ordinal);
        private static readonly object _lock = new object();
        private static int _seq;

        /// <summary>
        /// A PROCESS-GLOBAL mirror of the registry, keyed the same way but holding only
        /// <see cref="MethodInfo"/>.
        ///
        /// WHY THIS IS NECESSARY. Every expression the extension builds starts with
        /// <c>Assembly.LoadFile(@"&lt;path&gt;")</c>, and LoadFile caches by PATH: load the same DLL
        /// from two different paths and you get two Assembly instances with two independent copies
        /// of every static field. The redirect expression would then look up a key in a brand-new,
        /// empty <see cref="_byKey"/> and throw "no replica with key ..." — which the debugger
        /// surfaces as a bare TargetInvocationException, telling the analyst nothing.
        ///
        /// That is not hypothetical: the path is embedded in an expression a human can retype, and
        /// the first person to try it hit exactly this. Hanging the registry off the AppDomain
        /// instead means any instance of this engine can find replicas registered by any other.
        ///
        /// Only BCL types cross the boundary (Dictionary, string, MethodInfo), because a second
        /// engine instance's <see cref="Entry"/> is a DIFFERENT type and could not be cast.
        /// </summary>
        private const string AppDomainSlot = "DynamicMethodInspector.Replica.Registry.v1";

        private static Dictionary<string, MethodInfo> GlobalRegistry()
        {
            // Not perfectly race-free across two engine instances (they hold different _lock
            // objects), but this only runs from a debugger func-eval with the process paused.
            lock (_lock)
            {
                var d = AppDomain.CurrentDomain.GetData(AppDomainSlot) as Dictionary<string, MethodInfo>;
                if (d is null)
                {
                    d = new Dictionary<string, MethodInfo>(StringComparer.Ordinal);
                    AppDomain.CurrentDomain.SetData(AppDomainSlot, d);
                }
                return d;
            }
        }

        // ================================================================ load

        /// <summary>
        /// Rebuild <paramref name="dynamicMethodOrDelegate"/>, load the result into THIS process as
        /// an in-memory assembly, and return a description of it.
        ///
        /// Deliberately returns a delimited string rather than an object: this is invoked through a
        /// debugger func-eval, and a string is the only rich thing DbgValue.RawValue carries.
        ///
        /// Format (all fields URL-ish escaped for '|' and newlines by <see cref="Esc"/>):
        ///
        ///     DMIR1|OK|key|assemblySimpleName|typeFullName|methodName|returnType|paramTypes|warnings|delegateType
        ///     DMIR1|ERR|message
        ///
        /// delegateType is the C#-parseable type name of the input when it was a Delegate, and
        /// empty when it was a raw DynamicMethod — the extension uses it to decide whether it can
        /// hand back a ready-to-paste redirect or has to fall back to the trampoline.
        ///
        /// The method is NOT invoked and nothing is JIT-compiled here; that is the whole point.
        /// The analyst sets a breakpoint first, and the program's own call arrives later.
        /// </summary>
        public static string Load(object dynamicMethodOrDelegate)
        {
            try
            {
                return LoadCore(dynamicMethodOrDelegate);
            }
            catch (Exception ex)
            {
                return ResultVersion + "|ERR|" + Esc(ex.GetType().Name + ": " + ex.Message);
            }
        }

        private static string LoadCore(object dynamicMethodOrDelegate)
        {
            // If the analyst right-clicked a DELEGATE (the common case — that is how generated code
            // is consumed), remember its type in C#-parseable form. That lets the extension hand
            // back a redirect expression that can be pasted with no editing at all, instead of
            // making the analyst work out and type `(System.Func<int,int>)` themselves.
            string delegateTypeName = string.Empty;
            if (dynamicMethodOrDelegate is Delegate inputDelegate)
                delegateTypeName = CSharpTypeName(inputDelegate.GetType());

            object dm = Dumper.NormalizeForReplica(dynamicMethodOrDelegate);
            if (dm is null)
            {
                return ResultVersion + "|ERR|" + Esc("not a DynamicMethod or a DynamicMethod-backed delegate: " +
                    (dynamicMethodOrDelegate is null ? "null" : dynamicMethodOrDelegate.GetType().FullName));
            }

            MethodData data = Dumper.ExtractMethodData(dm);
            if (data.IL is null)
            {
                return ResultVersion + "|ERR|" + Esc(
                    "no IL available - has the method been emitted yet? (a replica needs the IL, " +
                    "but NOT a prior execution)");
            }

            // forExecution: emit IgnoresAccessChecksTo and make every rebuilt method public.
            // See AssemblyRebuilder.RebuildToBytes for why that is only done on this path.
            byte[] pe = AssemblyRebuilder.RebuildToBytes(data, forExecution: true);

            Assembly asm;
            try
            {
                asm = Assembly.Load(pe);
            }
            catch (Exception ex)
            {
                return ResultVersion + "|ERR|" + Esc(
                    "the rebuilt assembly was produced but could not be loaded: " +
                    ex.GetType().Name + ": " + ex.Message);
            }

            Type container = asm.GetType("DynMethodDump.Container", throwOnError: false);
            if (container is null)
                return ResultVersion + "|ERR|" + Esc("the loaded replica has no DynMethodDump.Container type");

            string entryName = ReadEntryPointName(container) ?? MakeIdentifier(data.Name);
            MethodInfo mi = container.GetMethod(entryName,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (mi is null)
                return ResultVersion + "|ERR|" + Esc("the loaded replica has no method named '" + entryName + "'");

            var entry = new Entry
            {
                Method = mi,
                Assembly = asm,
                OriginalName = data.Name ?? "dynmethod",
                ParamTypes = ParamTypesOf(mi),
                ReturnType = mi.ReturnType,
                WarningCount = CountWarnings(container),
            };

            Dictionary<string, MethodInfo> global = GlobalRegistry();
            lock (_lock)
            {
                // Uniqueness has to hold across the whole process, not just this instance: two
                // engine instances each start their counter at 1.
                string candidate;
                do
                {
                    candidate = "R" + Interlocked.Increment(ref _seq).ToString(CultureInfo.InvariantCulture) +
                                "_" + MakeIdentifier(entry.OriginalName);
                }
                while (global.ContainsKey(candidate));

                entry.Key = candidate;
                _byKey[candidate] = entry;
                global[candidate] = mi;
            }

            var sb = new StringBuilder();
            sb.Append(ResultVersion).Append("|OK|");
            sb.Append(Esc(entry.Key)).Append('|');
            sb.Append(Esc(asm.GetName().Name)).Append('|');
            sb.Append(Esc(container.FullName)).Append('|');
            sb.Append(Esc(mi.Name)).Append('|');
            sb.Append(Esc(FormatType(entry.ReturnType))).Append('|');
            sb.Append(Esc(FormatParams(entry.ParamTypes))).Append('|');
            sb.Append(entry.WarningCount.ToString(CultureInfo.InvariantCulture)).Append('|');
            sb.Append(Esc(delegateTypeName));
            return sb.ToString();
        }

        // ================================================================ redirection

        /// <summary>
        /// An OPEN delegate over the replica — use when the original was
        /// <c>dm.CreateDelegate(delegateType)</c> with no target.
        ///
        /// Paste into the Watch window, assigning over whatever field or variable holds the
        /// original delegate. From that point the program's own calls land in the replica.
        /// </summary>
        public static Delegate MakeDelegate(string key, Type delegateType)
        {
            Entry e = Require(key);
            if (delegateType is null) throw new ArgumentNullException(nameof(delegateType));
            return Delegate.CreateDelegate(delegateType, e.Method);
        }

        /// <summary>
        /// A CLOSED delegate over the replica — use when the original was
        /// <c>dm.CreateDelegate(delegateType, target)</c>.
        ///
        /// A DynamicMethod closure is just "the first parameter is the target", and the replica
        /// reproduces the parameter list exactly (AssemblyRebuilder.CreateMethodShell takes it
        /// straight from DynamicMethod.GetParameters()), so the same binding reproduces.
        /// </summary>
        public static Delegate MakeDelegate(string key, Type delegateType, object target)
        {
            Entry e = Require(key);
            if (delegateType is null) throw new ArgumentNullException(nameof(delegateType));
            return Delegate.CreateDelegate(delegateType, target, e.Method);
        }

        /// <summary>
        /// THE ONE YOU ACTUALLY WANT. Build a delegate over the replica that matches an EXISTING
        /// delegate — same delegate type, same target.
        ///
        /// The alternative is making the analyst spell out the delegate type in a Watch expression,
        /// which means knowing it, typing it correctly and getting the closure right. Handing the
        /// existing delegate over instead reduces the redirect to a single expression that works
        /// whether the original was open or closed:
        ///
        ///     someField = (Func&lt;int,int&gt;)Replica.MakeDelegateLike("R1_x", someField)
        ///
        /// <c>existing.Target</c> is null for an open delegate and the captured object for a closed
        /// one, and a DynamicMethod closure is exactly "the first parameter is the target" — which
        /// the replica reproduces, because its parameter list comes verbatim from
        /// DynamicMethod.GetParameters().
        /// </summary>
        public static Delegate MakeDelegateLike(string key, Delegate existing)
        {
            if (existing is null)
                throw new ArgumentNullException(nameof(existing),
                    "pass the delegate you are about to replace; its type and target are copied from it");
            Entry e = Require(key);
            Type delegateType = existing.GetType();
            object target = existing.Target;
            return target is null
                ? Delegate.CreateDelegate(delegateType, e.Method)
                : Delegate.CreateDelegate(delegateType, target, e.Method);
        }

        /// <summary>
        /// A DynamicMethod whose entire body is "call the replica".
        ///
        /// For when the program stores the <see cref="DynamicMethod"/> itself rather than a
        /// delegate — you cannot put a real MethodInfo in a DynamicMethod-typed field, but you can
        /// put THIS there. Whatever the program does with it afterwards (CreateDelegate, Invoke,
        /// an <c>is DynamicMethod</c> check) still works, and execution passes through three
        /// instructions of invisible LCG straight into the replica, where the breakpoint is waiting.
        /// </summary>
        public static DynamicMethod MakeTrampoline(string key)
        {
            Entry e = Require(key);
            var dm = new DynamicMethod(
                e.Method.Name + "__trampoline", e.ReturnType, e.ParamTypes,
                e.Method.Module, skipVisibility: true);

            ILGenerator il = dm.GetILGenerator();
            for (int i = 0; i < e.ParamTypes.Length; i++)
                il.Emit(OpCodes.Ldarg, i);
            il.Emit(OpCodes.Call, e.Method);
            il.Emit(OpCodes.Ret);
            return dm;
        }

        /// <summary>The replica's MethodInfo, for anything the two helpers above don't cover.</summary>
        public static MethodInfo GetMethod(string key) => Require(key).Method;

        /// <summary>
        /// Call the replica directly with the given arguments.
        ///
        /// NOTE: if you call this from the Watch window it runs inside a func-eval, and dnSpy
        /// ignores every breakpoint while evaluating ("Never check breakpoints when we're
        /// evaluating", DnDebugger.cs:1001) — so you will get the return value and nothing else.
        /// To actually stop inside the replica, redirect the program's own call instead.
        /// </summary>
        public static object Invoke(string key, params object[] args) =>
            Require(key).Method.Invoke(null, args ?? new object[0]);

        /// <summary>Every replica loaded so far, one per line. For orientation.</summary>
        public static string List()
        {
            var sb = new StringBuilder();
            lock (_lock)
            {
                if (_byKey.Count == 0)
                    return "(no replicas loaded)";
                foreach (Entry e in _byKey.Values)
                {
                    sb.Append(e.Key).Append("  ")
                      .Append(FormatType(e.ReturnType)).Append(' ')
                      .Append(e.Method.DeclaringType.FullName).Append("::").Append(e.Method.Name)
                      .Append(FormatParams(e.ParamTypes))
                      .Append("   [from ").Append(e.OriginalName).Append(']');
                    if (e.WarningCount != 0)
                        sb.Append("  (").Append(e.WarningCount).Append(" warning(s))");
                    sb.Append('\n');
                }
            }
            return sb.ToString();
        }

        private static Entry Require(string key)
        {
            if (key is null) throw new ArgumentNullException(nameof(key));

            lock (_lock)
            {
                Entry e;
                if (_byKey.TryGetValue(key, out e))
                    return e;
            }

            // Not in THIS instance. It may still have been registered by another instance of this
            // same engine, loaded from a different path — see AppDomainSlot.
            MethodInfo mi = null;
            Dictionary<string, MethodInfo> global = GlobalRegistry();
            lock (global)
            {
                global.TryGetValue(key, out mi);
            }

            if (mi is not null)
            {
                var revived = new Entry
                {
                    Key = key,
                    Method = mi,
                    Assembly = mi.DeclaringType?.Assembly,
                    OriginalName = mi.Name,
                    ParamTypes = ParamTypesOf(mi),
                    ReturnType = mi.ReturnType,
                    WarningCount = 0,
                };
                lock (_lock) { _byKey[key] = revived; }
                return revived;
            }

            throw new ArgumentException(
                "no replica with key '" + key + "'.\n" + Status() +
                "\nIf 'process-wide' is 0, the replica was never loaded (or was loaded into a " +
                "different process). If it is non-zero but your key is not listed, you are using a " +
                "stale key — re-run \"Prepare debuggable DynamicMethod replica\" and paste the " +
                "expression it gives you verbatim.");
        }

        /// <summary>
        /// Diagnostics, as a string so it displays directly in a Watch row.
        ///
        /// Exists because the debugger shows only the TYPE of an exception thrown inside a
        /// func-eval — "TargetInvocationException" and nothing else. When a redirect fails this is
        /// how you find out why.
        /// </summary>
        public static string Status()
        {
            var sb = new StringBuilder();
            sb.Append("engine assembly : ").Append(SafeLocation()).Append('\n');
            lock (_lock)
                sb.Append("this instance   : ").Append(_byKey.Count).Append(" replica(s)\n");

            Dictionary<string, MethodInfo> global = GlobalRegistry();
            lock (global)
            {
                sb.Append("process-wide    : ").Append(global.Count).Append(" replica(s)\n");
                foreach (KeyValuePair<string, MethodInfo> kv in global)
                {
                    sb.Append("    ").Append(kv.Key).Append("  ->  ")
                      .Append(kv.Value.DeclaringType?.FullName ?? "?").Append("::")
                      .Append(kv.Value.Name).Append('\n');
                }
            }
            return sb.ToString();
        }

        private static string SafeLocation()
        {
            try
            {
                string loc = typeof(Replica).Assembly.Location;
                return string.IsNullOrEmpty(loc) ? "<no location>" : loc;
            }
            catch { return "<unavailable>"; }
        }

        // ================================================================ helpers

        private static Type[] ParamTypesOf(MethodInfo mi)
        {
            ParameterInfo[] ps = mi.GetParameters();
            var types = new Type[ps.Length];
            for (int i = 0; i < ps.Length; i++)
                types[i] = ps[i].ParameterType;
            return types;
        }

        private static string ReadEntryPointName(Type container)
        {
            try
            {
                FieldInfo f = container.GetField(AssemblyRebuilder.EntryPointFieldName,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                return f?.GetRawConstantValue() as string;
            }
            catch { return null; }
        }

        private static int CountWarnings(Type container)
        {
            int n = 0;
            try
            {
                foreach (FieldInfo f in container.GetFields(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                {
                    if (f.IsLiteral && f.Name.StartsWith("__Warning_", StringComparison.Ordinal))
                        n++;
                }
            }
            catch { }
            return n;
        }

        /// <summary>
        /// A type name a C# expression evaluator will actually parse.
        ///
        /// <c>Type.FullName</c> is no good here: for <c>Func&lt;int,int&gt;</c> it produces
        /// <c>System.Func`2[[System.Int32, ...],[System.Int32, ...]]</c>, which is an assembly-
        /// qualified reflection string, not C#. The redirect expression has to be cast to the
        /// delegate's type, and that cast is typed into dnSpy's Watch window, so it has to be
        /// <c>System.Func&lt;System.Int32, System.Int32&gt;</c>.
        /// </summary>
        private static string CSharpTypeName(Type t)
        {
            if (t is null) return "object";

            if (t.IsArray)
            {
                int rank = t.GetArrayRank();
                return CSharpTypeName(t.GetElementType()) +
                       "[" + new string(',', rank - 1) + "]";
            }

            if (t.IsGenericType && !t.IsGenericTypeDefinition)
            {
                string name = t.GetGenericTypeDefinition().FullName ?? t.Name;
                int tick = name.IndexOf('`');
                if (tick >= 0) name = name.Substring(0, tick);
                var sb = new StringBuilder(name.Replace('+', '.')).Append('<');
                Type[] args = t.GetGenericArguments();
                for (int i = 0; i < args.Length; i++)
                {
                    if (i != 0) sb.Append(", ");
                    sb.Append(CSharpTypeName(args[i]));
                }
                return sb.Append('>').ToString();
            }

            return (t.FullName ?? t.Name).Replace('+', '.');
        }

        private static string FormatType(Type t)
        {
            if (t is null) return "?";
            try { return DynamicScopeResolver.FormatType(t); }
            catch { return t.Name; }
        }

        private static string FormatParams(Type[] types)
        {
            var sb = new StringBuilder("(");
            for (int i = 0; i < types.Length; i++)
            {
                if (i != 0) sb.Append(", ");
                sb.Append(FormatType(types[i]));
            }
            return sb.Append(')').ToString();
        }

        /// <summary>Escape the field separator and newlines so the result survives one string.</summary>
        private static string Esc(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.Replace("\\", "\\\\").Replace("|", "\\p").Replace("\r", "").Replace("\n", "\\n");
        }

        private static string MakeIdentifier(string s)
        {
            if (string.IsNullOrEmpty(s)) return "DynMethod";
            var chars = s.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
                if (!char.IsLetterOrDigit(chars[i]) && chars[i] != '_') chars[i] = '_';
            string r = new string(chars);
            if (!char.IsLetter(r[0]) && r[0] != '_') r = "_" + r;
            return r.Length > 60 ? r.Substring(0, 60) : r;
        }
    }
}
