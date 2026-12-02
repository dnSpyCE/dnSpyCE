using System;
using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace DynamicMethodInspector
{
    /// <summary>
    /// A vararg call site: <c>ILGenerator.EmitCall(op, method, optionalParameterTypes)</c>.
    ///
    /// The MethodBase alone is NOT enough to rebuild the call — a vararg call site carries its own
    /// signature (the fixed parameters, a SENTINEL, then the actual variable arguments), and two
    /// calls to the same vararg method with different optional arguments are different call sites.
    /// That signature lives in the entry's SignatureHelper, so we carry the raw blob out with the
    /// target and let the rebuilder decode it.
    /// </summary>
    internal sealed class VarArgCallSite
    {
        /// <summary>The target method, when it is a normal one.</summary>
        public readonly MethodBase Method;
        /// <summary>The target when it is itself a DynamicMethod (rare), else null.</summary>
        public readonly object DynamicMethodTarget;
        /// <summary>Raw call-site signature blob, or null if it could not be obtained.</summary>
        public readonly byte[] Signature;

        public VarArgCallSite(MethodBase method, object dynamicMethodTarget, byte[] signature)
        {
            Method = method;
            DynamicMethodTarget = dynamicMethodTarget;
            Signature = signature;
        }

        public object Target
        {
            get { return (object)Method ?? DynamicMethodTarget; }
        }
    }

    /// <summary>
    /// Marks a call site we can decode for display but deliberately refuse to rebuild, because the
    /// rebuilt IL would be silently wrong.
    /// </summary>
    internal sealed class UnsupportedCallSite
    {
        public readonly string Reason;
        public readonly object Target;   // MethodBase / DynamicMethod / null
        public UnsupportedCallSite(string reason, object target) { Reason = reason; Target = target; }
    }

    /// <summary>
    /// Resolves the "dynamic tokens" embedded in a DynamicMethod's IL back to real members.
    ///
    /// DynamicMethod does NOT use the module's metadata tables; instead each token's low 24 bits
    /// index a per-method <c>DynamicScope</c> token list. The entry types are a small closed set,
    /// and getting this set wrong is the single biggest source of "unresolved token" failures:
    ///
    ///   string                 ldstr
    ///   RuntimeTypeHandle      ldtoken/newobj/... on a non-generic type
    ///   IRuntimeMethodInfo     method on a NON-generic, NON-array declaring type
    ///   IRuntimeFieldInfo      field with a NULL declaring type (module-level global field only)
    ///   GenericMethodInfo      method whose declaring type is generic OR an array
    ///   GenericFieldInfo       ANY field with a non-null declaring type   <-- see note
    ///   byte[]                 standalone signature (calli)
    ///   DynamicMethod          nested / recursive dynamic method
    ///   VarArgMethod           vararg call site
    ///
    /// NOTE on GenericFieldInfo — this is NOT a generics-only path. DynamicILGenerator does:
    ///     token = field.DeclaringType == null ? GetTokenFor(f) : GetTokenFor(f, f.DeclaringType);
    /// and the two-arg overload always allocates a GenericFieldInfo. Since virtually every field
    /// has a declaring type, essentially EVERY ldfld/stfld/ldsfld/stsfld in a DynamicMethod lands
    /// in a GenericFieldInfo entry. v1.1 had no branch for it at all, so field access failed
    /// wholesale and every rebuild containing a field reference degraded to a text dump.
    ///
    /// Two output modes:
    ///   * <see cref="Resolve"/>       -> human-readable text (for the IL dump).
    ///   * <see cref="ResolveMember"/> -> the live managed member for dnlib import.
    ///
    /// MUST run inside the process that owns the DynamicMethod: the runtime handles are only valid
    /// there.
    /// </summary>
    internal sealed class DynamicScopeResolver
    {
        private readonly IList _tokens; // ArrayList (Framework) or List<object> (Core)
        private readonly Module _ownerModule;

        public DynamicScopeResolver(object dynamicScope) : this(dynamicScope, null) { }

        /// <param name="ownerModule">
        /// DynamicMethod.Module, used only as a fallback for signature tokens (see
        /// <see cref="ResolveSigTypeToken"/>). Never used for IL-stream tokens, which are always
        /// DynamicScope indices.
        /// </param>
        public DynamicScopeResolver(object dynamicScope, Module ownerModule)
        {
            if (dynamicScope != null)
            {
                object list = ReflectionUtil.GetStemField(dynamicScope, "tokens");
                _tokens = ReflectionUtil.AsList(list);
            }
            _ownerModule = ownerModule;
        }

        public bool HasScope { get { return _tokens != null; } }

        /// <summary>
        /// Resolve a TypeDefOrRefEncoded *coded index* as embedded in a signature blob —
        /// NOT the same thing as an IL-stream token.
        ///
        /// ECMA-335 II.23.2.8: value = (rid &lt;&lt; 2) | tag, tag 0=TypeDef 1=TypeRef 2=TypeSpec.
        /// SignatureHelper.AddToken() encodes DynamicScope tokens through exactly that path, and a
        /// DynamicScope type token is always MetadataTokenType.TypeDef | index — so for tag 0 the
        /// rid IS the DynamicScope index. That is the normal encoding on the DynamicILInfo path,
        /// where the caller hand-builds the blob out of GetTokenFor() results.
        ///
        /// A blob built with SignatureHelper.GetLocalVarSigHelper(module) instead carries real
        /// metadata tokens for that module, hence the module fallback.
        ///
        /// Returns null when neither source produces a Type; the caller then prints the decoded
        /// token rather than silently substituting a wrong type.
        /// </summary>
        public Type ResolveSigTypeToken(int codedIndex)
        {
            int rid = codedIndex >> 2;
            int tag = codedIndex & 3;
            if (rid <= 0)
                return null;

            // 1) DynamicScope. Only tag 0 can be one — the scope never mints TypeRef/TypeSpec.
            //    The "is Type" check also rejects a coincidental index that holds a string or a
            //    method info, so a false positive can't quietly become a wrong local type.
            if (tag == 0 && _tokens != null)
            {
                Type t = ResolveMember(rid) as Type;
                if (t != null)
                    return t;
            }

            // 2) Real metadata in the owning module.
            if (_ownerModule != null)
            {
                int table = tag == 1 ? 0x01000000 : (tag == 2 ? 0x1B000000 : 0x02000000);
                try { return _ownerModule.ResolveType(table | rid); }
                catch { }
            }

            return null;
        }

        /// <summary>Decoded form of a signature coded index, for diagnostics.</summary>
        public static string DescribeSigTypeToken(int codedIndex)
        {
            int rid = codedIndex >> 2;
            int tag = codedIndex & 3;
            int table = tag == 1 ? 0x01000000 : (tag == 2 ? 0x1B000000 : 0x02000000);
            return "0x" + (table | rid).ToString("X8", CultureInfo.InvariantCulture);
        }

        private object EntryAt(int token)
        {
            if (_tokens == null) return null;
            int index = token & 0x00FFFFFF;
            if (index < 0 || index >= _tokens.Count) return null;
            return _tokens[index];
        }

        /// <summary>Resolve a token (as embedded in the IL stream) to display text.</summary>
        public string Resolve(int token)
        {
            if (_tokens == null)
                return "<no scope>";
            int index = token & 0x00FFFFFF;
            if (index < 0 || index >= _tokens.Count)
                return "<token index " + index + " out of range>";
            object raw = _tokens[index];
            return FormatMember(ResolveEntryToMember(raw), raw);
        }

        /// <summary>Render a standalone signature blob, decoded when possible.</summary>
        private string FormatSigBlob(byte[] sig)
        {
            // v2.3: the blob is a real signature and we now have a parser for it, so show the
            // decoded form. The hex is kept as a suffix rather than replaced - when a signature
            // fails to round-trip, the bytes are the only thing that lets you work out why.
            SigDecoder.MethodSigInfo info = null;
            try { info = SigDecoder.DecodeMethodSig(sig, this); }
            catch { }

            var sb = new StringBuilder();
            if (info != null)
                sb.Append("/* sig: ").Append(info.Text).Append(" | ");
            else
                sb.Append("/* standalone sig (undecodable), ").Append(sig.Length).Append(" bytes: ");

            int show = Math.Min(sig.Length, 32);
            for (int i = 0; i < show; i++)
                sb.Append(sig[i].ToString("X2", CultureInfo.InvariantCulture));
            if (sig.Length > show) sb.Append("...");
            sb.Append(" */");
            return sb.ToString();
        }

        /// <summary>
        /// Resolve a token to a live managed member: System.Type, MethodBase, FieldInfo,
        /// string (ldstr), byte[] (standalone sig), a DynamicMethod (nested), or an
        /// <see cref="UnsupportedCallSite"/>. Returns null if it cannot be resolved.
        /// </summary>
        public object ResolveMember(int token)
        {
            return ResolveEntryToMember(EntryAt(token));
        }

        // Convert a raw DynamicScope entry into a usable managed member.
        private static object ResolveEntryToMember(object entry)
        {
            if (entry == null) return null;

            if (entry is string) return entry;                 // ldstr
            if (entry is Type) return entry;                   // RuntimeType stored directly
            if (entry is byte[]) return entry;                 // standalone sig (calli)
            if (entry is MethodBase) return entry;             // some versions expose directly
            if (entry is FieldInfo) return entry;

            // Boxed handles. Check these BEFORE the name-based probes: a boxed RuntimeMethodHandle
            // has "RuntimeMethodHandle" in its type name and would otherwise fall into the
            // IRuntimeMethodInfo branch below.
            if (entry is RuntimeMethodHandle)
            {
                try { return MethodBase.GetMethodFromHandle((RuntimeMethodHandle)entry); } catch { }
                return null;
            }
            if (entry is RuntimeFieldHandle)
            {
                try { return FieldInfo.GetFieldFromHandle((RuntimeFieldHandle)entry); } catch { }
                return null;
            }
            if (entry is RuntimeTypeHandle)
            {
                try { return Type.GetTypeFromHandle((RuntimeTypeHandle)entry); } catch { }
                return null;
            }

            // nested / recursive dynamic method -> return the DynamicMethod object itself
            if (ReflectionUtil.IsType(entry, "System.Reflection.Emit.DynamicMethod"))
                return entry;

            // method on a generic/array declaring type: method handle + type context
            if (ReflectionUtil.TypeNameIs(entry, "GenericMethodInfo"))
            {
                object m = MemberFromGenericMethodInfo(entry);
                if (m != null) return m;
            }

            // field with a declaring type: field handle + type context  (the common field path!)
            if (ReflectionUtil.TypeNameIs(entry, "GenericFieldInfo"))
            {
                object f = MemberFromGenericFieldInfo(entry);
                if (f != null) return f;
            }

            // vararg call site
            if (ReflectionUtil.TypeNameIs(entry, "VarArgMethod"))
                return MemberFromVarArgMethod(entry);

            // IRuntimeMethodInfo stub (RuntimeMethodInfo / RuntimeMethodInfoStub)
            if (ReflectionUtil.ImplementsInterface(entry, "IRuntimeMethodInfo") ||
                entry.GetType().Name.IndexOf("RuntimeMethodInfo", StringComparison.Ordinal) >= 0)
            {
                MethodBase m = MethodFromRuntimeMethodInfo(entry);
                if (m != null) return m;
            }

            // IRuntimeFieldInfo stub (RuntimeFieldInfo / RuntimeFieldInfoStub)
            if (ReflectionUtil.ImplementsInterface(entry, "IRuntimeFieldInfo") ||
                entry.GetType().Name.IndexOf("RuntimeFieldInfo", StringComparison.Ordinal) >= 0)
            {
                FieldInfo f = FieldFromRuntimeFieldInfo(entry);
                if (f != null) return f;
            }

            // Last resort: an unknown wrapper that nevertheless holds handles we understand.
            // (Future-proofing: if the BCL renames GenericMethodInfo/GenericFieldInfo we still win.)
            object salvaged = SalvageFromHandleFields(entry);
            if (salvaged != null) return salvaged;

            return null;
        }

        // Format a resolved member (or fall back using the raw entry) to display text.
        // Instance rather than static since v2.3: decoding a calli signature blob needs the scope
        // to resolve the type tokens inside it.
        private string FormatMember(object member, object rawEntry)
        {
            if (member is string) return "\"" + Escape((string)member) + "\"";
            if (member is Type) return FormatType((Type)member);
            if (member is byte[]) return FormatSigBlob((byte[])member);

            // MUST precede the MethodBase test: DynamicMethod derives from MethodInfo derives from
            // MethodBase, so ordering it after would make this branch dead code and a nested
            // dynamic method would print as an ordinary call. That matters precisely here — the
            // only way a user reads this text is when the rebuild bailed out with "call targets a
            // nested DynamicMethod", and they are reading it to find out WHERE.
            if (member != null &&
                ReflectionUtil.IsType(member, "System.Reflection.Emit.DynamicMethod"))
            {
                object name = ReflectionUtil.InvokeMethod(member, "get_Name");
                return "method '" + name + "' /* nested DynamicMethod - not rebuildable */";
            }

            if (member is MethodBase) return FormatMethod((MethodBase)member);
            if (member is FieldInfo) return FormatField((FieldInfo)member);

            var varArg = member as VarArgCallSite;
            if (varArg != null)
            {
                string target = varArg.Method != null
                    ? FormatMethod(varArg.Method)
                    : (varArg.Target != null ? varArg.Target.ToString() : "?");
                string sigText = null;
                try
                {
                    SigDecoder.MethodSigInfo vi = SigDecoder.DecodeMethodSig(varArg.Signature, this);
                    if (vi != null) sigText = vi.Text;
                }
                catch { }
                return target + "  /* vararg call site" +
                       (sigText != null ? ", sig: " + sigText : "") + " */";
            }

            var bad = member as UnsupportedCallSite;
            if (bad != null)
            {
                string target = bad.Target is MethodBase
                    ? FormatMethod((MethodBase)bad.Target)
                    : (bad.Target != null ? bad.Target.ToString() : "?");
                return target + "  /* " + bad.Reason + " */";
            }

            if (rawEntry == null) return "<null>";
            return "<" + rawEntry.GetType().Name + ": " + rawEntry + ">";
        }

        // --- GenericMethodInfo { RuntimeMethodHandle m_methodHandle; RuntimeTypeHandle m_context } ---
        //
        // v1.1 read GetStemField(entry, "handle") -> looked for m_handle/_handle, which does not
        // exist. The unboxing of null then threw, the exception was swallowed, and the token came
        // back unresolved. Any DynamicMethod calling List<T>.Add, Dictionary<K,V>.get_Item, an
        // array method, ... failed to rebuild. We now locate both handles BY TYPE.
        private static object MemberFromGenericMethodInfo(object entry)
        {
            try
            {
                object handle = ReflectionUtil.GetValueOfType(
                    entry, typeof(RuntimeMethodHandle), "methodHandle", "handle", "method");
                object ctx = ReflectionUtil.GetValueOfType(
                    entry, typeof(RuntimeTypeHandle), "context", "typeContext", "type");

                if (!(handle is RuntimeMethodHandle))
                    return null;

                var methodHandle = (RuntimeMethodHandle)handle;

                if (ctx is RuntimeTypeHandle)
                {
                    var typeHandle = (RuntimeTypeHandle)ctx;
                    // A default(RuntimeTypeHandle) context means "no declaring type"; the 2-arg
                    // overload would throw, so fall through to the 1-arg one.
                    if (typeHandle.Value != IntPtr.Zero)
                        return MethodBase.GetMethodFromHandle(methodHandle, typeHandle);
                }
                return MethodBase.GetMethodFromHandle(methodHandle);
            }
            catch { return null; }
        }

        // --- GenericFieldInfo { RuntimeFieldHandle m_fieldHandle; RuntimeTypeHandle m_context } ---
        // NEW in v1.2. See the class-level note: this is the ordinary field path, not an edge case.
        private static object MemberFromGenericFieldInfo(object entry)
        {
            try
            {
                object handle = ReflectionUtil.GetValueOfType(
                    entry, typeof(RuntimeFieldHandle), "fieldHandle", "handle", "field");
                object ctx = ReflectionUtil.GetValueOfType(
                    entry, typeof(RuntimeTypeHandle), "context", "typeContext", "type");

                if (!(handle is RuntimeFieldHandle))
                    return null;

                var fieldHandle = (RuntimeFieldHandle)handle;

                if (ctx is RuntimeTypeHandle)
                {
                    var typeHandle = (RuntimeTypeHandle)ctx;
                    if (typeHandle.Value != IntPtr.Zero)
                        return FieldInfo.GetFieldFromHandle(fieldHandle, typeHandle);
                }
                return FieldInfo.GetFieldFromHandle(fieldHandle);
            }
            catch { return null; }
        }

        // --- VarArgMethod { RuntimeMethodInfo m_method; DynamicMethod m_dynamicMethod; SignatureHelper m_signature } ---
        //
        // v1.1 read m_method twice and so could never see m_dynamicMethod. v1.2 recovered the
        // target but still refused to rebuild, because a vararg call site carries an extra
        // signature — the fixed parameters, a SENTINEL, then the actual variable arguments — that
        // is genuinely not recoverable from the MethodBase.
        //
        // It IS recoverable from m_signature, which is a SignatureHelper. Pull the blob out and
        // hand it over; SigDecoder.DecodeMethodSig already understands SENTINEL, and the rebuilder
        // turns the result into a MemberRef with a vararg signature. The same
        // InternalGetSignatureArray / GetSignature pair is what the extractor uses to read an
        // unbaked ILGenerator's local signature, so this is a known-good access path.
        private static object MemberFromVarArgMethod(object entry)
        {
            MethodBase method = null;
            object dynamicTarget = null;
            try
            {
                foreach (object candidate in ReflectionUtil.GetAllValuesAssignableTo(entry, typeof(object)))
                {
                    if (method == null && candidate is MethodBase &&
                        !ReflectionUtil.IsType(candidate, "System.Reflection.Emit.DynamicMethod"))
                    {
                        method = (MethodBase)candidate;
                    }
                    else if (dynamicTarget == null &&
                             ReflectionUtil.IsType(candidate, "System.Reflection.Emit.DynamicMethod"))
                    {
                        dynamicTarget = candidate;
                    }
                }
            }
            catch { }

            byte[] blob = null;
            try
            {
                object sigHelper = ReflectionUtil.GetStemField(entry, "signature");
                if (sigHelper != null)
                {
                    blob = sigHelper as byte[];
                    if (blob == null)
                        blob = ReflectionUtil.InvokeMethod(sigHelper, "InternalGetSignatureArray") as byte[];
                    if (blob == null)
                        blob = ReflectionUtil.InvokeMethod(sigHelper, "GetSignature") as byte[];
                }
            }
            catch { }

            if (blob == null || blob.Length == 0)
            {
                return new UnsupportedCallSite(
                    "vararg call site (its SignatureHelper could not be read)",
                    (object)method ?? dynamicTarget);
            }

            return new VarArgCallSite(method, dynamicTarget, blob);
        }

        /// <summary>
        /// Unknown wrapper type: if it carries exactly the handle fields we know how to use, use
        /// them. Keeps the resolver working if a future runtime renames the wrapper classes.
        /// </summary>
        private static object SalvageFromHandleFields(object entry)
        {
            try
            {
                object mh = ReflectionUtil.GetValueOfType(entry, typeof(RuntimeMethodHandle));
                object fh = ReflectionUtil.GetValueOfType(entry, typeof(RuntimeFieldHandle));
                object th = ReflectionUtil.GetValueOfType(entry, typeof(RuntimeTypeHandle));

                bool hasCtx = th is RuntimeTypeHandle && ((RuntimeTypeHandle)th).Value != IntPtr.Zero;

                if (mh is RuntimeMethodHandle)
                {
                    return hasCtx
                        ? MethodBase.GetMethodFromHandle((RuntimeMethodHandle)mh, (RuntimeTypeHandle)th)
                        : MethodBase.GetMethodFromHandle((RuntimeMethodHandle)mh);
                }
                if (fh is RuntimeFieldHandle)
                {
                    return hasCtx
                        ? FieldInfo.GetFieldFromHandle((RuntimeFieldHandle)fh, (RuntimeTypeHandle)th)
                        : FieldInfo.GetFieldFromHandle((RuntimeFieldHandle)fh);
                }
                if (hasCtx)
                    return Type.GetTypeFromHandle((RuntimeTypeHandle)th);
            }
            catch { }
            return null;
        }

        private static MethodBase MethodFromRuntimeMethodInfo(object stub)
        {
            try
            {
                ConstructorInfo ctor = FindSingleArgCtor(typeof(RuntimeMethodHandle), stub.GetType());
                if (ctor != null)
                {
                    var rmh = (RuntimeMethodHandle)ctor.Invoke(new object[] { stub });
                    return MethodBase.GetMethodFromHandle(rmh);
                }
            }
            catch { }
            return null;
        }

        private static FieldInfo FieldFromRuntimeFieldInfo(object stub)
        {
            try
            {
                ConstructorInfo ctor = FindSingleArgCtor(typeof(RuntimeFieldHandle), stub.GetType());
                if (ctor != null)
                {
                    var rfh = (RuntimeFieldHandle)ctor.Invoke(new object[] { stub });
                    return FieldInfo.GetFieldFromHandle(rfh);
                }
            }
            catch { }
            return null;
        }

        private static ConstructorInfo FindSingleArgCtor(Type handleType, Type argType)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            foreach (ConstructorInfo c in handleType.GetConstructors(flags))
            {
                ParameterInfo[] ps = c.GetParameters();
                if (ps.Length == 1 && ps[0].ParameterType.IsAssignableFrom(argType))
                    return c;
            }
            return null;
        }

        // ---------- formatting ----------

        public static string FormatType(Type t)
        {
            if (t == null) return "<null type>";
            return t.FullName ?? t.ToString();
        }

        public static string FormatMethod(MethodBase m)
        {
            if (m == null) return "<null method>";
            var sb = new StringBuilder();
            var mi = m as MethodInfo;
            if (mi != null)
                sb.Append(FormatType(mi.ReturnType)).Append(' ');
            if (m.DeclaringType != null)
                sb.Append(FormatType(m.DeclaringType)).Append("::");
            sb.Append(m.Name);
            if (m.IsGenericMethod)
            {
                Type[] ga = m.GetGenericArguments();
                sb.Append('<');
                for (int i = 0; i < ga.Length; i++) { if (i != 0) sb.Append(", "); sb.Append(FormatType(ga[i])); }
                sb.Append('>');
            }
            sb.Append('(');
            ParameterInfo[] ps = m.GetParameters();
            for (int i = 0; i < ps.Length; i++)
            {
                if (i != 0) sb.Append(", ");
                sb.Append(FormatType(ps[i].ParameterType));
            }
            sb.Append(')');
            return sb.ToString();
        }

        public static string FormatField(FieldInfo f)
        {
            if (f == null) return "<null field>";
            var sb = new StringBuilder();
            sb.Append(FormatType(f.FieldType)).Append(' ');
            if (f.DeclaringType != null)
                sb.Append(FormatType(f.DeclaringType)).Append("::");
            sb.Append(f.Name);
            return sb.ToString();
        }

        private static string Escape(string s)
        {
            var sb = new StringBuilder(s.Length + 8);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\t': sb.Append("\\t"); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }
    }
}
