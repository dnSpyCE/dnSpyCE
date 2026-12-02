using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;

namespace DynamicMethodInspector
{
    /// <summary>
    /// Public entry point. Extracts and disassembles the IL of a runtime DynamicMethod.
    ///
    /// This class is designed to run *inside the process that created the DynamicMethod*
    /// (i.e. the debuggee), because a DynamicMethod's tokens index a private DynamicScope and its
    /// handles are only valid in that process. It accepts a DynamicMethod, an RTDynamicMethod
    /// (what <c>Delegate.Method</c> returns), or a Delegate created from a DynamicMethod, and
    /// unwraps to the underlying DynamicMethod automatically.
    /// </summary>
    public static class Dumper
    {
        public const string Version = "2.4.1";

        static Dumper()
        {
            // The rebuild path (AssemblyRebuilder) needs dnlib.dll. When this engine is loaded into
            // a debuggee via Assembly.LoadFile, the CLR won't automatically find dnlib.dll sitting
            // next to it, so resolve it from our own directory on demand.
            TryRegisterDnlibResolver();
        }

        /// <summary>
        /// Force the engine (and dnlib) to load and JIT without doing any real work.
        ///
        /// The dnSpy extension calls this in a separate, earlier func-eval. dnSpy's default
        /// func-eval timeout is 1 second (DbgLanguage.DefaultFuncEvalTimeout) and a cold
        /// Assembly.LoadFile + dnlib JIT alone can exceed that; splitting the warm-up out keeps
        /// each individual evaluation short. Returns the engine version, or "<c>version!error</c>"
        /// when dnlib could not be loaded — the extension has no other way to find that out before
        /// it burns the whole extraction timeout on a load failure.
        /// </summary>
        public static string Warmup()
        {
            using (ExtractionScope.Enter())
            {
                try
                {
                    AssemblyRebuilder.Warmup();
                    return Version;
                }
                catch (Exception ex)
                {
                    // v2.4: do NOT swallow this. A missing/unloadable dnlib.dll used to look like a
                    // successful warm-up and then failed again 60 seconds later as a generic
                    // "rebuild was not possible".
                    return Version + "!" + ex.GetType().Name + ": " + ex.Message;
                }
            }
        }

        /// <summary>
        /// A-1: build a debuggable REPLICA of this DynamicMethod and load it into this process.
        /// See <see cref="Replica"/> for what that buys and what it costs. Never throws.
        /// </summary>
        public static string LoadReplica(object dynamicMethodOrDelegate)
        {
            using (ExtractionScope.Enter())
                return Replica.Load(dynamicMethodOrDelegate);
        }

        /// <summary>Unwrap a delegate / RTDynamicMethod to the DynamicMethod, for <see cref="Replica"/>.</summary>
        internal static object NormalizeForReplica(object input) => Normalize(input);

        /// <summary>Disassemble to a string. Never throws — errors are embedded in the output.</summary>
        public static string Dump(object dynamicMethodOrDelegate)
        {
            using (ExtractionScope.Enter())
                return DumpCore(dynamicMethodOrDelegate);
        }

        private static string DumpCore(object dynamicMethodOrDelegate)
        {
            try
            {
                object dm = Normalize(dynamicMethodOrDelegate);
                if (dm == null)
                    return "// Not a DynamicMethod / DynamicMethod-backed delegate: " +
                           (dynamicMethodOrDelegate == null ? "null"
                               : dynamicMethodOrDelegate.GetType().FullName);
                return new Extractor(dm).BuildText();
            }
            catch (Exception ex)
            {
                return "// Dump failed: " + ex + "\n";
            }
        }

        /// <summary>
        /// Rebuild the DynamicMethod into a real assembly on disk and return its path. dnSpy can
        /// open that .dll like any other module and show BOTH the IL and the decompiled C# through
        /// its normal pipeline.
        ///
        /// Throws <see cref="RebuildUnsupportedException"/> when the IL uses a construct we refuse
        /// to rebuild (calli, vararg call site, nested DynamicMethod); callers should catch that
        /// and fall back to <see cref="DumpToFile(object,string)"/>.
        /// </summary>
        public static string RebuildToAssembly(object dynamicMethodOrDelegate, string path)
        {
            using (ExtractionScope.Enter())
                return RebuildToAssemblyCore(dynamicMethodOrDelegate, path);
        }

        private static string RebuildToAssemblyCore(object dynamicMethodOrDelegate, string path)
        {
            object dm = Normalize(dynamicMethodOrDelegate);
            if (dm == null)
                throw new ArgumentException("Not a DynamicMethod / DynamicMethod-backed delegate.");

            MethodData data = new Extractor(dm).ToData();
            if (data.IL == null)
                throw new InvalidOperationException(
                    "No IL available — has the method been emitted / invoked yet?");

            if (string.IsNullOrEmpty(path))
                path = MakeTempPath(data.Name ?? "dynmethod", ".dll");

            return AssemblyRebuilder.Rebuild(data, path);
        }

        /// <summary>
        /// Convenience for the dnSpy command: try to produce a decompilable assembly; if that isn't
        /// possible, fall back to writing the IL text dump. Always returns a file path and never
        /// throws. The returned path ends in ".dll" (open it for IL + C#) or ".il" (IL text only).
        /// </summary>
        public static string RebuildOrDump(object dynamicMethodOrDelegate)
        {
            using (ExtractionScope.Enter())
                return RebuildOrDumpCore(dynamicMethodOrDelegate);
        }

        private static string RebuildOrDumpCore(object dynamicMethodOrDelegate)
        {
            string rebuildError = null;
            try
            {
                return RebuildToAssembly(dynamicMethodOrDelegate, null);
            }
            catch (Exception ex)
            {
                rebuildError = DescribeFailure(ex);
            }

            // calli / vararg / nested DynamicMethod / any rebuild issue -> IL text is still useful.
            // Record WHY we fell back, so the user isn't left guessing why they got a .il file.
            try
            {
                string text = Dump(dynamicMethodOrDelegate);
                text = "// NOTE: assembly rebuild was not possible, emitting IL text instead.\n" +
                       "//       reason: " + rebuildError + "\n\n" + text;
                string path = MakeTempPath(SafeNameOf(dynamicMethodOrDelegate), ".il");
                File.WriteAllText(path, text, Encoding.UTF8);
                return path;
            }
            catch (Exception ex2)
            {
                return "// Dump failed: " + ex2.Message;
            }
        }

        // ================================================================
        // v2.0: in-memory transport
        //
        // The dnSpy extension no longer wants a file path — it wants the bytes, so that neither
        // process ever touches the disk. DbgValue.RawValue can only carry primitives and strings,
        // so the transport is a byte[]: the extension asks the debugger for the array's data
        // address (DbgValue.GetRawAddressValue) and reads it straight out of the debuggee's heap
        // with DbgProcess.ReadMemory.
        //
        // One evaluation has to cover both possible outcomes (a rebuilt PE, or the IL-text
        // fallback when the IL uses something we refuse to rebuild), so the byte[] is a tagged
        // frame rather than a bare payload:
        //
        //     [0..3]    magic  "DMI1"  (ASCII)
        //     [4]       kind   1 = PE assembly, 2 = IL text (UTF-8), 3 = error text (UTF-8)
        //     [5..8]    name length in bytes, little-endian int32
        //     [9..12]   payload length in bytes, little-endian int32
        //     [13..]    name, UTF-8, no BOM  (the DynamicMethod's name, for display / doc naming)
        //     [..]      payload
        //
        // Lengths are little-endian regardless of host endianness so the extension can parse the
        // frame without knowing anything about the debuggee.
        // ================================================================

        public const byte KindAssembly = 1;
        public const byte KindIlText = 2;
        public const byte KindError = 3;

        /// <summary>
        /// The single entry point the dnSpy extension func-evals. Try to rebuild a real assembly;
        /// on failure fall back to the IL text dump; on total failure return an error frame.
        /// Never throws and never writes a file.
        /// </summary>
        public static byte[] RebuildOrDumpBytes(object dynamicMethodOrDelegate)
        {
            using (ExtractionScope.Enter())
                return RebuildOrDumpBytesCore(dynamicMethodOrDelegate);
        }

        private static byte[] RebuildOrDumpBytesCore(object dynamicMethodOrDelegate)
        {
            string name;
            try { name = SafeNameOf(dynamicMethodOrDelegate); }
            catch { name = "dynmethod"; }

            string rebuildError;
            try
            {
                object dm = Normalize(dynamicMethodOrDelegate);
                if (dm == null)
                    return Frame(KindError, name,
                        "Not a DynamicMethod / DynamicMethod-backed delegate: " +
                        (dynamicMethodOrDelegate == null ? "null"
                            : dynamicMethodOrDelegate.GetType().FullName));

                MethodData data = new Extractor(dm).ToData();
                if (data.IL == null)
                    throw new InvalidOperationException(
                        "No IL available - has the method been emitted / invoked yet?");

                return Frame(KindAssembly, name, AssemblyRebuilder.RebuildToBytes(data));
            }
            catch (Exception ex)
            {
                rebuildError = DescribeFailure(ex);
            }

            // calli / vararg / nested DynamicMethod / any rebuild issue -> IL text is still useful.
            try
            {
                string text =
                    "// NOTE: assembly rebuild was not possible, emitting IL text instead.\n" +
                    "//       reason: " + rebuildError + "\n\n" +
                    Dump(dynamicMethodOrDelegate);
                return Frame(KindIlText, name, text);
            }
            catch (Exception ex2)
            {
                return Frame(KindError, name,
                    "Rebuild failed: " + rebuildError + "\nIL dump also failed: " + ex2.Message);
            }
        }

        /// <summary>
        /// v2.4: name the exception TYPE as well as its message.
        ///
        /// The single most common rebuild failure is a dnlib ModuleWriterException whose message is
        /// "Error calculating max stack value...", which reads like a bug in the caller's IL. Making
        /// the type visible ("ModuleWriterException: ...") at least tells the analyst which layer
        /// refused, and an OutOfMemoryException — whose Message is famously uninformative — becomes
        /// identifiable.
        /// </summary>
        private static string DescribeFailure(Exception ex)
        {
            if (ex == null) return "<unknown>";
            if (ex is RebuildUnsupportedException)
                return ex.Message;
            return ex.GetType().Name + ": " + ex.Message;
        }

        private static byte[] Frame(byte kind, string name, string payloadText)
        {
            return Frame(kind, name, new UTF8Encoding(false).GetBytes(payloadText ?? string.Empty));
        }

        private static byte[] Frame(byte kind, string name, byte[] payload)
        {
            if (payload == null) payload = new byte[0];
            byte[] nameBytes = new UTF8Encoding(false).GetBytes(name ?? "dynmethod");

            var frame = new byte[13 + nameBytes.Length + payload.Length];
            frame[0] = (byte)'D'; frame[1] = (byte)'M'; frame[2] = (byte)'I'; frame[3] = (byte)'1';
            frame[4] = kind;
            WriteI4LE(frame, 5, nameBytes.Length);
            WriteI4LE(frame, 9, payload.Length);
            Buffer.BlockCopy(nameBytes, 0, frame, 13, nameBytes.Length);
            Buffer.BlockCopy(payload, 0, frame, 13 + nameBytes.Length, payload.Length);
            return frame;
        }

        private static void WriteI4LE(byte[] buf, int offset, int value)
        {
            buf[offset] = (byte)value;
            buf[offset + 1] = (byte)(value >> 8);
            buf[offset + 2] = (byte)(value >> 16);
            buf[offset + 3] = (byte)(value >> 24);
        }

        /// <summary>Disassemble and write to a file. Returns the full path written.</summary>
        public static string DumpToFile(object dynamicMethodOrDelegate)
        {
            using (ExtractionScope.Enter())
                return DumpToFileCore1(dynamicMethodOrDelegate);
        }

        private static string DumpToFileCore1(object dynamicMethodOrDelegate)
        {
            return DumpToFile(dynamicMethodOrDelegate, null);
        }

        /// <summary>
        /// Disassemble and write to <paramref name="path"/> (or a %TEMP% file if null).
        /// This 2-arg overload has a stable (object, string) signature for reflection-based
        /// invocation from a func-eval. Returns the full path written.
        /// </summary>
        public static string DumpToFile(object dynamicMethodOrDelegate, string path)
        {
            using (ExtractionScope.Enter())
                return DumpToFileCore2(dynamicMethodOrDelegate, path);
        }

        private static string DumpToFileCore2(object dynamicMethodOrDelegate, string path)
        {
            string text = Dump(dynamicMethodOrDelegate);
            if (string.IsNullOrEmpty(path))
                path = MakeTempPath(SafeNameOf(dynamicMethodOrDelegate), ".il");
            File.WriteAllText(path, text, Encoding.UTF8);
            return path;
        }

        // ---- helpers ----

        private static string SafeNameOf(object dynamicMethodOrDelegate)
        {
            try
            {
                object dm = Normalize(dynamicMethodOrDelegate);
                if (dm != null)
                    return (string)ReflectionUtil.InvokeMethod(dm, "get_Name") ?? "dynmethod";
            }
            catch { }
            return "dynmethod";
        }

        private static int _tempSeq;

        private static string MakeTempPath(string name, string extension)
        {
            // A per-process counter as well as the timestamp: two dumps inside the same second
            // would otherwise produce the same path and the second would silently overwrite the
            // first. Only the manual/fallback path still writes files at all, but that is exactly
            // the path someone uses when they are already having trouble.
            int seq = System.Threading.Interlocked.Increment(ref _tempSeq);
            return Path.Combine(Path.GetTempPath(),
                SanitizeFileName(name) + "_" +
                DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_" +
                seq.ToString(CultureInfo.InvariantCulture) + extension);
        }

        // ---- input normalization ----
        private static object Normalize(object input)
        {
            if (input == null)
                return null;

            // A delegate created from a DynamicMethod -> its Method is an RTDynamicMethod.
            var del = input as Delegate;
            if (del != null)
                input = del.Method;

            if (input == null)
                return null;

            // Already a DynamicMethod?
            if (ReflectionUtil.IsType(input, "System.Reflection.Emit.DynamicMethod"))
                return input;

            // RTDynamicMethod (nested in DynamicMethod) -> unwrap owner.
            if (input.GetType().Name == "RTDynamicMethod")
            {
                object owner = ReflectionUtil.GetStemField(input, "owner");
                if (owner == null)
                    owner = FindFieldOfType(input, "System.Reflection.Emit.DynamicMethod");
                return owner;
            }

            return null;
        }

        private static object FindFieldOfType(object obj, string typeFullName)
        {
            for (Type t = obj.GetType(); t != null; t = t.BaseType)
            {
                foreach (FieldInfo fi in t.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
                {
                    object v = fi.GetValue(obj);
                    if (ReflectionUtil.IsType(v, typeFullName))
                        return v;
                }
            }
            return null;
        }

        /// <summary>
        /// Snapshot a DynamicMethod into a <see cref="MethodData"/>.
        ///
        /// Exists so AssemblyRebuilder can recurse into NESTED DynamicMethods: when a rebuilt body
        /// contains a call whose token resolves to another DynamicMethod, the rebuilder extracts
        /// that one too and emits it as a sibling method rather than abandoning the whole rebuild.
        /// Extractor stays private to Dumper; this is the only door into it.
        ///
        /// Deliberately does NOT open an ExtractionScope: it is only ever called from inside a
        /// rebuild that already has one open, and the depth counter must reflect real entry points.
        /// </summary>
        internal static MethodData ExtractMethodData(object dynamicMethod)
        {
            if (dynamicMethod == null)
                throw new ArgumentNullException("dynamicMethod");
            return new Extractor(dynamicMethod).ToData();
        }

        private static string SanitizeFileName(string s)
        {
            if (string.IsNullOrEmpty(s)) return "dynmethod";
            foreach (char c in Path.GetInvalidFileNameChars())
                s = s.Replace(c, '_');
            return s.Length > 60 ? s.Substring(0, 60) : s;
        }

        private static int _dnlibHooked;

        /// <summary>
        /// Nesting depth of our own work on THIS thread. The dnlib assembly-resolve hook only
        /// answers while this is positive.
        ///
        /// This is the difference between an analysis tool and a tool that changes what it is
        /// analysing. The hook is attached to the debuggee's AppDomain for the life of the process
        /// and cannot be detached safely, so without a guard it answers every "dnlib" load request
        /// the TARGET makes for the rest of the session — and targets that carry their own dnlib
        /// are not an edge case here, they are the normal case: obfuscators, packers and .NET
        /// protectors ship it routinely. Handing them our copy, at our version, silently changes
        /// the behaviour of the program under analysis.
        ///
        /// ThreadStatic rather than a plain counter because the extension evaluates with
        /// DbgEvaluationContextOptions.RunAllThreads, so the debuggee's other threads really are
        /// running while we work; scoping to the func-eval thread keeps their loads untouched.
        /// </summary>
        [ThreadStatic] private static int _extracting;

        private struct ExtractionScope : IDisposable
        {
            public static ExtractionScope Enter() { _extracting++; return new ExtractionScope(); }
            public void Dispose() { _extracting--; }
        }

        private static void TryRegisterDnlibResolver()
        {
            if (System.Threading.Interlocked.Exchange(ref _dnlibHooked, 1) != 0)
                return;
            try
            {
                AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
                {
                    try
                    {
                        // Inert unless we are the ones asking. See the _extracting remarks.
                        if (_extracting <= 0)
                            return null;
                        string simple = new AssemblyName(args.Name).Name;
                        if (!string.Equals(simple, "dnlib", StringComparison.OrdinalIgnoreCase))
                            return null;
                        string dir = Path.GetDirectoryName(typeof(Dumper).Assembly.Location);
                        if (string.IsNullOrEmpty(dir)) return null;
                        string candidate = Path.Combine(dir, "dnlib.dll");
                        return File.Exists(candidate) ? Assembly.LoadFrom(candidate) : null;
                    }
                    catch { return null; }
                };
            }
            catch { /* best effort */ }
        }

        // ================================================================
        // The actual extraction, kept private to the Dumper facade.
        // ================================================================
        private sealed class Extractor
        {
            private readonly object _dm;              // DynamicMethod
            private readonly List<string> _warnings = new List<string>();
            private string _source = "<none>";

            private byte[] _il;
            private int _maxStack;
            private bool _initLocals;
            private byte[] _localSig;
            private object _scope;
            private Array _ehArray;                    // __ExceptionInfo[]
            private int _ehCount = -1;
            private byte[] _ehHeader;                  // raw EH section (DynamicILInfo path)
            private Type _returnType;
            private Type[] _paramTypes = new Type[0];
            private string[] _paramNames = new string[0];

            public Extractor(object dm)
            {
                _dm = dm;
                Extract();
            }

            /// <summary>Snapshot the pieces the dnlib rebuilder needs.</summary>
            public MethodData ToData()
            {
                // Deliberately not an object initializer: Extract() APPENDS to _warnings, so the
                // clause list has to be built before the warning list is snapshotted. Relying on
                // object-initializer evaluation order for that would be a trap for the next reader.
                List<EhClause> clauses =
                    ExceptionInfoExtractor.Extract(_ehArray, _ehCount, _ehHeader, _warnings);

                return new MethodData
                {
                    Name = SafeName(),
                    ReturnType = _returnType,
                    ParamTypes = _paramTypes,
                    ParamNames = _paramNames,
                    IL = _il,
                    MaxStack = _maxStack,
                    InitLocals = _initLocals,
                    LocalSig = _localSig,
                    Scope = _scope,
                    OwnerModule = SafeOwnerModule(),
                    Clauses = clauses,
                    Warnings = new List<string>(_warnings),
                };
            }

            /// <summary>
            /// DynamicMethod.Module — only used as a fallback when a signature blob carries real
            /// metadata tokens instead of DynamicScope ones. For an anonymously hosted method this
            /// is the host module and simply fails to resolve, which is harmless.
            /// </summary>
            private Module SafeOwnerModule()
            {
                try { return ReflectionUtil.InvokeMethod(_dm, "get_Module") as Module; }
                catch { return null; }
            }

            private string SafeName()
            {
                try { return (string)ReflectionUtil.InvokeMethod(_dm, "get_Name") ?? "DynMethod"; }
                catch { return "DynMethod"; }
            }

            private void Extract()
            {
                // public metadata on DynamicMethod
                try { _initLocals = (bool)ReflectionUtil.InvokeMethod(_dm, "get_InitLocals"); }
                catch { _initLocals = true; }

                try { _returnType = ReflectionUtil.InvokeMethod(_dm, "get_ReturnType") as Type; }
                catch { }
                try
                {
                    var ps = ReflectionUtil.InvokeMethod(_dm, "GetParameters") as ParameterInfo[];
                    if (ps != null)
                    {
                        _paramTypes = new Type[ps.Length];
                        _paramNames = new string[ps.Length];
                        for (int i = 0; i < ps.Length; i++)
                        {
                            _paramTypes[i] = ps[i].ParameterType;
                            // Only set when the generator called DefineParameter(); otherwise null,
                            // and the rebuilder emits no ParamDef rather than an empty one.
                            try { _paramNames[i] = ps[i].Name; } catch { }
                        }
                    }
                }
                catch { }

                object resolver = ReflectionUtil.GetStemField(_dm, "resolver");
                object generator = ReflectionUtil.GetStemField(_dm, "ilGenerator");
                object ilInfo = GetDynamicILInfoField(_dm);   // v1.3: third construction path

                if (resolver != null)
                {
                    _source = "DynamicResolver";
                    _il = ReflectionUtil.GetStemField(resolver, "code") as byte[];
                    _localSig = ReflectionUtil.GetStemField(resolver, "localSignature") as byte[];
                    _scope = ReflectionUtil.GetStemField(resolver, "scope");
                    object ss = ReflectionUtil.GetStemField(resolver, "stackSize");
                    if (ss is int) _maxStack = (int)ss;

                    _ehArray = ReflectionUtil.GetStemField(resolver, "exceptions") as Array;

                    // DynamicILInfo path: m_exceptions is null and the clauses are a raw EH section.
                    _ehHeader = ReflectionUtil.GetStemField(resolver, "exceptionHeader") as byte[];
                    if (_ehArray == null && _ehHeader != null && _ehHeader.Length > 0)
                        _source = "DynamicResolver (DynamicILInfo)";
                }

                // ------------------------------------------------------------------
                // v1.3: DynamicILInfo path.
                //
                // A DynamicMethod built through GetDynamicILInfo() + SetCode/SetLocalSignature/
                // SetExceptions keeps EVERYTHING on the DynamicILInfo object. m_ilGenerator stays
                // null (the two are mutually exclusive) and m_resolver is only created when the
                // method is actually prepared — DynamicMethod.GetMethodDescriptor() / first
                // invoke / CreateDelegate + call. Until then both sources v1.2 looked at are null
                // even though the full IL is sitting right there in m_DynamicILInfo.m_code.
                // ------------------------------------------------------------------
                if ((_il == null || _il.Length == 0) && ilInfo != null)
                {
                    _source = "DynamicILInfo (not baked yet)";

                    _il = IlInfoBytes(ilInfo, "code", "get_Code");

                    if (_scope == null)
                    {
                        _scope = ReflectionUtil.GetStemField(ilInfo, "scope");
                        if (_scope == null)
                            _scope = SafeInvoke(ilInfo, "get_DynamicScope");
                    }

                    if (_localSig == null || _localSig.Length == 0)
                        _localSig = IlInfoBytes(ilInfo, "localSignature", "get_LocalSignature");

                    // SetExceptions() takes a raw ECMA-335 method data section — exactly what
                    // ExceptionInfoExtractor.FromRawSection already knows how to parse. There is
                    // never a __ExceptionInfo[] on this path.
                    if (_ehHeader == null || _ehHeader.Length == 0)
                        _ehHeader = IlInfoBytes(ilInfo, "exceptions", "get_Exceptions");

                    if (_maxStack <= 0)
                    {
                        object ms = ReflectionUtil.GetStemField(ilInfo, "maxStackSize");
                        if (ms == null) ms = SafeInvoke(ilInfo, "get_MaxStackSize");
                        if (ms is int) _maxStack = (int)ms;
                    }

                    if (_il == null || _il.Length == 0)
                        _warnings.Add("m_DynamicILInfo is present but its code buffer is empty — " +
                                      "SetCode() has not been called yet.");
                }

                // If no resolver yet (method not baked), fall back to the live ILGenerator.
                if ((_il == null || _il.Length == 0) && generator != null)
                {
                    _source = "DynamicILGenerator (unbaked)";
                    try { _il = ReflectionUtil.InvokeMethod(generator, "BakeByteArray") as byte[]; }
                    catch (Exception ex) { _warnings.Add("BakeByteArray failed: " + Unwrap(ex).Message); }

                    try
                    {
                        object ms = ReflectionUtil.InvokeMethod(generator, "GetMaxStackSize");
                        if (ms is int) _maxStack = (int)ms;
                    }
                    catch { }

                    if (_scope == null)
                        _scope = ReflectionUtil.GetStemField(generator, "scope");

                    if (_localSig == null)
                    {
                        object sigHelper = ReflectionUtil.GetStemField(generator, "localSignature");
                        if (sigHelper != null)
                        {
                            // The ILGenerator holds a SignatureHelper, not a byte[].
                            _localSig = ReflectionUtil.InvokeMethod(sigHelper, "InternalGetSignatureArray") as byte[];
                            if (_localSig == null)
                                _localSig = ReflectionUtil.InvokeMethod(sigHelper, "GetSignature") as byte[];
                            if (_localSig == null)
                                _localSig = sigHelper as byte[];
                        }
                    }

                    if (_ehArray == null)
                    {
                        _ehArray = ReflectionUtil.GetStemField(generator, "exceptions") as Array;
                        object cnt = ReflectionUtil.GetStemField(generator, "exceptionCount");
                        if (cnt is int) _ehCount = (int)cnt;
                    }
                }

                if (_il == null)
                    _warnings.Add("Could not obtain IL: m_resolver, m_DynamicILInfo and " +
                                  "m_ilGenerator are all empty. Has the method been emitted yet?");
            }

            /// <summary>Reflection wraps every callee exception; the inner one is the useful one.</summary>
            private static Exception Unwrap(Exception ex)
            {
                var tie = ex as TargetInvocationException;
                return tie != null && tie.InnerException != null ? tie.InnerException : ex;
            }

            // ---------------------------------------------------------------- v1.3 helpers

            /// <summary>
            /// Read DynamicMethod.m_DynamicILInfo WITHOUT calling GetDynamicILInfo().
            ///
            /// Calling the public accessor would CREATE a DynamicILInfo when none exists (and build
            /// a method signature as a side effect), mutating the debuggee from inside a func-eval.
            /// We only ever want to observe.
            ///
            /// Located by field TYPE first (per the ReflectionUtil design note) so a runtime rename
            /// of m_DynamicILInfo doesn't break us; name probing is only the fallback. Note the
            /// capital D in the real field name — GetField is case-sensitive.
            /// </summary>
            private static object GetDynamicILInfoField(object dm)
            {
                object v = FindFieldValueByTypeName(dm, "DynamicILInfo");
                if (v != null)
                    return v;

                return ReflectionUtil.GetFieldValue(dm,
                    "m_DynamicILInfo", "_DynamicILInfo", "DynamicILInfo",
                    "m_dynamicILInfo", "_dynamicILInfo", "dynamicILInfo");
            }

            private static object FindFieldValueByTypeName(object obj, string simpleTypeName)
            {
                if (obj == null)
                    return null;
                const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                for (Type t = obj.GetType(); t != null; t = t.BaseType)
                {
                    foreach (FieldInfo fi in t.GetFields(any))
                    {
                        if (fi.FieldType.Name != simpleTypeName)
                            continue;
                        try
                        {
                            object v = fi.GetValue(obj);
                            if (v != null)
                                return v;
                        }
                        catch { }
                    }
                }
                return null;
            }

            /// <summary>
            /// Read a byte[] off a DynamicILInfo, field first then the internal property.
            /// The property matters on .NET Core/5+: LocalSignature lazily materialises an empty
            /// LocalVarSig when m_localSignature is still null, which keeps SigDecoder happy.
            /// </summary>
            private static byte[] IlInfoBytes(object ilInfo, string fieldStem, string propGetter)
            {
                byte[] b = ReflectionUtil.GetStemField(ilInfo, fieldStem) as byte[];
                if (b != null && b.Length > 0)
                    return b;
                return SafeInvoke(ilInfo, propGetter) as byte[] ?? b;
            }

            private static object SafeInvoke(object obj, string method)
            {
                try { return ReflectionUtil.InvokeMethod(obj, method); }
                catch { return null; }
            }

            public string BuildText()
            {
                var sb = new StringBuilder();
                var resolver = new DynamicScopeResolver(_scope, SafeOwnerModule());

                // ---- header ----
                string name = SafeStr(() => (string)ReflectionUtil.InvokeMethod(_dm, "get_Name"));
                string sig = BuildSignature();
                sb.Append("// ===== DynamicMethod IL dump (DynamicMethodInspector v").Append(Version).Append(") =====\n");
                sb.Append("// Name       : ").Append(name).Append('\n');
                sb.Append("// Signature  : ").Append(sig).Append('\n');
                sb.Append("// MaxStack   : ").Append(_maxStack).Append('\n');
                sb.Append("// InitLocals : ").Append(_initLocals).Append('\n');
                sb.Append("// Source     : ").Append(_source);
                if (!resolver.HasScope) sb.Append("  (no DynamicScope -> tokens shown raw)");
                sb.Append('\n');

                var textWarnings = new List<string>(_warnings);
                var clauses = ExceptionInfoExtractor.Extract(_ehArray, _ehCount, _ehHeader, textWarnings);

                // ---- locals (decoded first so their warnings join the block below) ----
                List<string> locals = SigDecoder.DecodeLocals(_localSig, resolver);

                foreach (string w in textWarnings)
                    sb.Append("// WARNING    : ").Append(w).Append('\n');
                sb.Append('\n');

                if (locals.Count > 0)
                {
                    sb.Append(".locals ").Append(_initLocals ? "init " : "").Append("(\n");
                    for (int i = 0; i < locals.Count; i++)
                    {
                        sb.Append("    [").Append(i).Append("] ").Append(locals[i]);
                        if (i != locals.Count - 1) sb.Append(',');
                        sb.Append('\n');
                    }
                    sb.Append(")\n\n");
                }

                // ---- exception handlers ----
                if (clauses.Count > 0)
                {
                    sb.Append("// exception handlers:\n");
                    int ci = -1;
                    foreach (EhClause c in clauses)
                    {
                        ci++;

                        // v2.4: a clause with a negative offset is one the rebuilder would drop.
                        // Rendering Hex4(-1) as "FFFFFFFF" made the text dump claim a try block
                        // that runs to IL_FFFFFFFF, which is not a thing. Flag it instead.
                        bool invalid = c.TryStart < 0 || c.TryEnd < 0 ||
                                       c.HandlerStart < 0 || c.HandlerEnd < 0 ||
                                       (c.Kind == EhClause.KindFilter && c.FilterStart < 0);
                        if (invalid)
                        {
                            sb.Append("//   [clause #").Append(ci)
                              .Append(" is incomplete (negative offsets) and would be dropped by the rebuilder]\n");
                        }

                        sb.Append("//   .try IL_").Append(Hex4(c.TryStart))
                          .Append(" to IL_").Append(Hex4(c.TryEnd)).Append('\n');
                        sb.Append("//       ");
                        switch (c.Kind)
                        {
                            case EhClause.KindCatch:
                                sb.Append("catch ").Append(
                                    c.CatchType != null ? DynamicScopeResolver.FormatType(c.CatchType)
                                    : (c.CatchToken != 0 ? resolver.Resolve(c.CatchToken) : "?"));
                                break;
                            case EhClause.KindFilter:
                                sb.Append("filter IL_").Append(Hex4(c.FilterStart));
                                break;
                            case EhClause.KindFinally: sb.Append("finally"); break;
                            case EhClause.KindFault: sb.Append("fault"); break;
                            default: sb.Append("clause(kind=").Append(c.Kind).Append(')'); break;
                        }
                        sb.Append(" handler IL_").Append(Hex4(c.HandlerStart))
                          .Append(" to IL_").Append(Hex4(c.HandlerEnd)).Append('\n');
                    }
                    sb.Append('\n');
                }

                // ---- IL ----
                if (_il != null)
                    sb.Append(ILDisassembler.Disassemble(_il, resolver.Resolve));
                else
                    sb.Append("// (no IL body available)\n");

                return sb.ToString();
            }

            private string BuildSignature()
            {
                try
                {
                    Type ret = ReflectionUtil.InvokeMethod(_dm, "get_ReturnType") as Type;
                    var pars = ReflectionUtil.InvokeMethod(_dm, "GetParameters") as ParameterInfo[];
                    var sb = new StringBuilder();
                    sb.Append(DynamicScopeResolver.FormatType(ret ?? typeof(void))).Append(' ');
                    sb.Append(SafeStr(() => (string)ReflectionUtil.InvokeMethod(_dm, "get_Name")));
                    sb.Append('(');
                    if (pars != null)
                    {
                        for (int i = 0; i < pars.Length; i++)
                        {
                            if (i != 0) sb.Append(", ");
                            sb.Append(DynamicScopeResolver.FormatType(pars[i].ParameterType));
                        }
                    }
                    sb.Append(')');
                    return sb.ToString();
                }
                catch (Exception ex) { return "<signature error: " + ex.Message + ">"; }
            }

            /// <summary>
            /// v2.4: never render a negative offset as a 32-bit hex blob. "IL_FFFFFFFF" reads like a
            /// real address; "&lt;invalid:-1&gt;" reads like what it is.
            /// </summary>
            private static string Hex4(int v)
            {
                return v < 0
                    ? "<invalid:" + v.ToString(CultureInfo.InvariantCulture) + ">"
                    : v.ToString("X4", CultureInfo.InvariantCulture);
            }

            private static string SafeStr(Func<string> f)
            {
                try { return f() ?? "<null>"; }
                catch (Exception ex) { return "<err: " + ex.Message + ">"; }
            }
        }
    }
}
