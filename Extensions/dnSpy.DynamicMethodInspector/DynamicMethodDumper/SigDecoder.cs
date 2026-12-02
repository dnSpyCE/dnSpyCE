using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace DynamicMethodInspector
{
    /// <summary>
    /// Decoder for a LocalVarSig blob (ECMA-335 II.23.2.6) as produced by
    /// <c>SignatureHelper</c> for a DynamicMethod, and for StandAloneMethodSig blobs
    /// (calli / vararg call sites).
    ///
    /// v1.1 had TWO parallel parsers (one producing Types for the rebuild, one producing text for
    /// the dump) whose element-type coverage did not match. The Type parser fell through to
    /// <c>default: return typeof(object)</c> for GENERICINST / ARRAY / CLASS / VALUETYPE / VAR /
    /// MVAR / FNPTR *without consuming the operand bytes*. The read position then desynchronised
    /// and every later local decoded to garbage — and because the slot COUNT still matched, nothing
    /// threw. Silent corruption.
    ///
    /// v1.2 uses ONE parser that always consumes exactly the right bytes and returns both a live
    /// <see cref="Type"/> (null when unresolvable) and display text. Anything genuinely unknown
    /// aborts the whole signature rather than silently sliding.
    ///
    /// ==================== v2.4 FIXES ====================
    ///
    /// (M) NESTED CUSTOM MODIFIERS. ECMA-335 II.23.2.12 spells the Type production as
    ///
    ///         Type ::= ... | SZARRAY CustomMod* Type | PTR CustomMod* Type
    ///
    ///     i.e. CMOD_REQD / CMOD_OPT may appear INSIDE a type, not only in the
    ///     ( Constraint | CustomMod )* run that precedes a local or a parameter. v2.3's
    ///     <see cref="ParseType"/> had no case for 0x1F / 0x20, so a perfectly legal
    ///     <c>volatile int*</c> or <c>modopt(X) int[]</c> fell into the "unsupported element type"
    ///     abort and took the WHOLE local signature down with it — every local then degraded to
    ///     System.Object. dnlib itself parses this by treating CModReqd/CModOpt as ordinary cases
    ///     of its recursive ReadType (dnlib 4.5.0, SignatureReader.cs:577-578), and that is
    ///     exactly what we now do.
    ///
    ///     A modifier nested inside a type cannot be carried on the managed <see cref="Type"/> we
    ///     hand to dnlib's importer, so it IS dropped from the rebuilt signature — but it is now
    ///     dropped LOUDLY (a note is reported to the caller) instead of taking the signature with it.
    ///
    /// (A) PER-SLOT DEGRADATION IS NO LONGER SILENT. v2.3 did
    ///
    ///         slots[i] = new SigSlot(p.ClrType ?? typeof(object), ...);
    ///
    ///     and warned only when the signature failed as a WHOLE. The call-site path
    ///     (AssemblyRebuilder.ImportSlot) warned about exactly the same degradation, so one file
    ///     had two standards. Every slot that could not be resolved now reports itself; see
    ///     <see cref="DecodeLocalSlots(byte[],DynamicScopeResolver,List{string})"/>.
    ///
    /// (C) ALLOCATION GUARDS. Every count read out of a blob is validated before it is used as an
    ///     array length, so a corrupt or hostile signature cannot make us allocate on its say-so.
    /// </summary>
    internal static class SigDecoder
    {
        // ECMA-335 element types
        private const byte ET_END = 0x00, ET_VOID = 0x01, ET_BOOL = 0x02, ET_CHAR = 0x03,
            ET_I1 = 0x04, ET_U1 = 0x05, ET_I2 = 0x06, ET_U2 = 0x07,
            ET_I4 = 0x08, ET_U4 = 0x09, ET_I8 = 0x0a, ET_U8 = 0x0b,
            ET_R4 = 0x0c, ET_R8 = 0x0d, ET_STRING = 0x0e, ET_PTR = 0x0f,
            ET_BYREF = 0x10, ET_VALUETYPE = 0x11, ET_CLASS = 0x12, ET_VAR = 0x13,
            ET_ARRAY = 0x14, ET_GENERICINST = 0x15, ET_TYPEDBYREF = 0x16,
            ET_I = 0x18, ET_U = 0x19, ET_FNPTR = 0x1b, ET_OBJECT = 0x1c,
            ET_SZARRAY = 0x1d, ET_MVAR = 0x1e,
            ET_CMOD_REQD = 0x1f, ET_CMOD_OPT = 0x20,
            ET_INTERNAL = 0x21, ET_SENTINEL = 0x41, ET_PINNED = 0x45;

        private const byte LOCAL_SIG = 0x07;

        /// <summary>Upper bound on any count decoded out of a blob before it is used as a length.</summary>
        private const int MaxCount = 0xFFFF;

        /// <summary>Parser state: the scope used to resolve tokens plus a place to record notes.</summary>
        private sealed class SigContext
        {
            public readonly DynamicScopeResolver Scope;
            public readonly List<string> Notes = new List<string>();
            public SigContext(DynamicScopeResolver scope) { Scope = scope; }
            public void Note(string s)
            {
                // Cheap de-duplication: the same modifier can appear on many slots, and a wall of
                // identical warnings is worse than one.
                if (!Notes.Contains(s))
                    Notes.Add(s);
            }
        }

        /// <summary>A decoded signature element: the live Type when we could resolve it, plus text.</summary>
        private struct Parsed
        {
            public Type ClrType;      // null when not resolvable in-process
            public string Text;
            public bool Pinned;       // ELEMENT_TYPE_PINNED was seen for this slot
            public CModEntry[] Mods;  // custom modifiers, in signature order (outermost first)
            public Parsed(Type t, string text) { ClrType = t; Text = text; Pinned = false; Mods = null; }
            public Parsed(Type t, string text, bool pinned) { ClrType = t; Text = text; Pinned = pinned; Mods = null; }
            public static Parsed Of(Type t) { return new Parsed(t, DynamicScopeResolver.FormatType(t)); }
        }

        /// <summary>One <c>modreq</c> / <c>modopt</c> on a signature slot.</summary>
        public struct CModEntry
        {
            public bool Required;
            /// <summary>The modifier type, or null when it could not be resolved in-process.</summary>
            public Type ModifierType;
            public CModEntry(bool required, Type modifierType)
            {
                Required = required;
                ModifierType = modifierType;
            }
        }

        /// <summary>
        /// One decoded signature slot — a local variable, a parameter, or a return type.
        ///
        /// Carries the things that are properties of the SLOT rather than of the type, and that
        /// are therefore lost if you reduce the slot to a <see cref="Type"/>:
        ///
        ///  * <see cref="Pinned"/>. dnSpy's decompiler reconstructs C# <c>fixed</c> statements from
        ///    pinned locals; drop the flag and every <c>fixed</c> block comes out as raw pointer
        ///    arithmetic.
        ///
        ///  * <see cref="Mods"/>. <c>modreq(IsVolatile)</c> is how a volatile local is marked. The
        ///    managed <see cref="Type"/> is identical with or without them.
        ///
        ///  * v2.4: <see cref="Text"/> and <see cref="Resolved"/>, so the caller can report an
        ///    unresolvable slot precisely instead of silently substituting System.Object.
        /// </summary>
        public struct SigSlot
        {
            public Type ClrType;
            public bool Pinned;
            public CModEntry[] Mods;
            /// <summary>Human-readable form of what the blob actually said.</summary>
            public string Text;
            /// <summary>false when the blob decoded cleanly but the type could not be bound in-process.</summary>
            public bool Resolved;

            public SigSlot(Type clrType, bool pinned, CModEntry[] mods)
            {
                ClrType = clrType;
                Pinned = pinned;
                Mods = mods;
                Text = clrType == null ? "<unresolved>" : DynamicScopeResolver.FormatType(clrType);
                Resolved = clrType != null;
            }

            public SigSlot(Type clrType, bool pinned, CModEntry[] mods, string text, bool resolved)
            {
                ClrType = clrType;
                Pinned = pinned;
                Mods = mods;
                Text = text;
                Resolved = resolved;
            }
        }

        private sealed class SigFormatException : Exception
        {
            public SigFormatException(string m) : base(m) { }
        }

        // ----------------------------------------------------------------- public API

        /// <summary>Decode to display strings for the IL text dump.</summary>
        public static List<string> DecodeLocals(byte[] sig)
        {
            return DecodeLocals(sig, null);
        }

        /// <summary>
        /// Decode to display strings, resolving metadata-form type tokens through the
        /// DynamicScope. Pass the scope whenever you have one: on the DynamicILInfo path the local
        /// signature is hand-built and uses ELEMENT_TYPE_CLASS/VALUETYPE + a coded token rather
        /// than the ELEMENT_TYPE_INTERNAL that DynamicILGenerator emits, so without the scope
        /// every non-primitive local degrades to "class token(0x...)".
        /// </summary>
        public static List<string> DecodeLocals(byte[] sig, DynamicScopeResolver scope)
        {
            var result = new List<string>();
            if (sig == null || sig.Length == 0)
                return result;

            var ctx = new SigContext(scope);
            try
            {
                int pos = 0;
                byte callConv = sig[pos++];
                if (callConv != LOCAL_SIG)
                {
                    result.Add("/* not a LOCAL_SIG (0x" + callConv.ToString("X2") + ") */");
                    return result;
                }
                int count = ReadCompressedUInt(sig, ref pos);
                if (count < 0 || count > MaxCount)
                {
                    result.Add("/* implausible local count " + count + " */");
                    return result;
                }
                for (int i = 0; i < count; i++)
                    result.Add(ParseLocal(sig, ref pos, ctx).Text);
            }
            catch (Exception ex)
            {
                result.Add("/* local sig parse stopped: " + ex.Message + "; raw=" + Hex(sig) + " */");
            }
            return result;
        }

        /// <summary>
        /// Decode to live <see cref="Type"/> objects. Returns null on total failure.
        /// </summary>
        public static Type[] DecodeLocalTypes(byte[] sig)
        {
            return DecodeLocalTypes(sig, null);
        }

        /// <summary>Scope-aware overload; see <see cref="DecodeLocals(byte[],DynamicScopeResolver)"/>.</summary>
        public static Type[] DecodeLocalTypes(byte[] sig, DynamicScopeResolver scope)
        {
            SigSlot[] slots = DecodeLocalSlots(sig, scope, null);
            if (slots == null)
                return null;
            var types = new Type[slots.Length];
            for (int i = 0; i < slots.Length; i++)
                types[i] = slots[i].ClrType;
            return types;
        }

        /// <summary>Back-compat overload that discards the per-slot diagnostics.</summary>
        public static SigSlot[] DecodeLocalSlots(byte[] sig, DynamicScopeResolver scope)
        {
            return DecodeLocalSlots(sig, scope, null);
        }

        /// <summary>
        /// Decode to <see cref="SigSlot"/>s — type, pinned flag and custom modifiers. This is what the
        /// rebuilder uses.
        ///
        /// Returns null on total failure (the caller then synthesises object locals from the max
        /// ldloc index).
        ///
        /// v2.4: an individual slot that decodes cleanly but cannot be BOUND in-process still
        /// becomes typeof(object) — there is nothing else it could become — but it now appends a
        /// warning to <paramref name="warnings"/> naming the slot and what the blob said. This is
        /// the same standard AssemblyRebuilder.ImportSlot already applied to calli / vararg
        /// call-site slots; before this change, local slots were the one place in the file where a
        /// silent downgrade was allowed.
        /// </summary>
        public static SigSlot[] DecodeLocalSlots(byte[] sig, DynamicScopeResolver scope,
                                                 List<string> warnings)
        {
            if (sig == null || sig.Length == 0)
                return new SigSlot[0];

            var ctx = new SigContext(scope);
            try
            {
                int pos = 0;
                byte callConv = sig[pos++];
                if (callConv != LOCAL_SIG)
                    return null;
                int count = ReadCompressedUInt(sig, ref pos);
                if (count < 0 || count > MaxCount)
                    return null;
                var slots = new SigSlot[count];
                for (int i = 0; i < count; i++)
                {
                    Parsed p = ParseLocal(sig, ref pos, ctx);
                    bool resolved = p.ClrType != null;
                    slots[i] = new SigSlot(p.ClrType ?? typeof(object), p.Pinned, p.Mods,
                                           p.Text ?? "<unknown>", resolved);

                    if (!resolved && warnings != null)
                    {
                        warnings.Add("local variable #" + i.ToString(CultureInfo.InvariantCulture) +
                                     " is declared as '" + (p.Text ?? "<unknown>") +
                                     "', which could not be resolved in this process and was " +
                                     "replaced with System.Object; the rebuilt local type is NOT exact");
                    }
                }

                if (warnings != null)
                {
                    foreach (string n in ctx.Notes)
                        warnings.Add("local variable signature: " + n);
                }
                return slots;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// A decoded StandAloneMethodSig — the blob a <c>calli</c> token points at.
        /// ECMA-335 II.23.2.3. Byref-ness is folded into the <see cref="Type"/>s (as <c>T&amp;</c>).
        /// </summary>
        public sealed class MethodSigInfo
        {
            /// <summary>Raw first byte of the blob. dnlib's CallingConvention enum mirrors it.</summary>
            public byte CallConv;
            public uint GenParamCount;
            /// <summary>Return slot: type plus any custom modifiers.</summary>
            public SigSlot ReturnSlot;
            /// <summary>Parameter slots, in order, including the vararg ones.</summary>
            public SigSlot[] ParamSlots = new SigSlot[0];
            /// <summary>Index of the first vararg parameter, or -1 when there is no sentinel.</summary>
            public int SentinelIndex = -1;
            /// <summary>Human-readable form, for diagnostics and the text dump.</summary>
            public string Text = "";
            /// <summary>Notes raised while decoding (dropped nested modifiers, ...). v2.4.</summary>
            public List<string> Notes = new List<string>();
        }

        /// <summary>
        /// Decode a StandAloneMethodSig. Returns null if the blob cannot be parsed, in which case
        /// the caller must NOT guess — a calli emitted against a wrong signature would decompile to
        /// something plausible and untrue.
        /// </summary>
        public static MethodSigInfo DecodeMethodSig(byte[] sig, DynamicScopeResolver scope)
        {
            if (sig == null || sig.Length == 0)
                return null;
            var ctx = new SigContext(scope);
            try
            {
                int pos = 0;
                byte callConv = sig[pos++];

                uint genParamCount = 0;
                if ((callConv & 0x10) != 0) // GENERIC
                {
                    int gpc = ReadCompressedUInt(sig, ref pos);
                    if (gpc < 0 || gpc > MaxCount)
                        return null;
                    genParamCount = (uint)gpc;
                }

                int paramCount = ReadCompressedUInt(sig, ref pos);
                // A corrupt blob can decode to an enormous count; refuse rather than allocate on it.
                if (paramCount < 0 || paramCount > MaxCount)
                    return null;

                Parsed ret = ParseParamOrRet(sig, ref pos, ctx);

                var pars = new SigSlot[paramCount];
                var text = new StringBuilder();
                text.Append(ret.Text).Append(" (");

                int sentinel = -1;
                for (int i = 0; i < paramCount; i++)
                {
                    // The sentinel marks where the varargs begin. It is a marker, not a parameter,
                    // so it does not consume one of the paramCount slots.
                    if (pos < sig.Length && sig[pos] == ET_SENTINEL)
                    {
                        pos++;
                        if (sentinel < 0) sentinel = i;
                    }

                    Parsed p = ParseParamOrRet(sig, ref pos, ctx);
                    pars[i] = new SigSlot(p.ClrType, false, p.Mods, p.Text ?? "<unknown>",
                                          p.ClrType != null);

                    if (i != 0) text.Append(", ");
                    if (sentinel == i) text.Append("..., ");
                    text.Append(p.Text);
                }
                text.Append(')');

                return new MethodSigInfo
                {
                    CallConv = callConv,
                    GenParamCount = genParamCount,
                    ReturnSlot = new SigSlot(ret.ClrType, false, ret.Mods, ret.Text ?? "<unknown>",
                                             ret.ClrType != null),
                    ParamSlots = pars,
                    SentinelIndex = sentinel,
                    Text = DescribeCallConv(callConv) + text.ToString(),
                    Notes = ctx.Notes,
                };
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Render the calling convention of a signature blob for the text dump.</summary>
        public static string DescribeCallConv(byte callConv)
        {
            string name;
            switch (callConv & 0x0F)
            {
                case 0x00: name = ""; break;              // DEFAULT (managed)
                case 0x01: name = "unmanaged cdecl "; break;
                case 0x02: name = "unmanaged stdcall "; break;
                case 0x03: name = "unmanaged thiscall "; break;
                case 0x04: name = "unmanaged fastcall "; break;
                case 0x05: name = "vararg "; break;
                default: name = "callconv(0x" + (callConv & 0x0F).ToString("X2") + ") "; break;
            }
            if ((callConv & 0x20) != 0) name += "instance ";
            if ((callConv & 0x40) != 0) name += "explicit ";
            return name;
        }

        /// <summary>
        /// Parse one Param or RetType: custom modifiers, then optional BYREF, then the type.
        /// ParseType already handles VOID and TYPEDBYREF, so they need no special case here.
        /// </summary>
        private static Parsed ParseParamOrRet(byte[] sig, ref int pos, SigContext ctx)
        {
            var prefix = new StringBuilder();
            var mods = new List<CModEntry>();
            ReadCustomMods(sig, ref pos, ctx, prefix, mods);

            bool byRef = false;
            if (pos < sig.Length && sig[pos] == ET_BYREF) { pos++; byRef = true; }

            Parsed p = ParseType(sig, ref pos, ctx);

            if (byRef)
            {
                Type t = p.ClrType;
                if (t != null) { try { t = t.MakeByRefType(); } catch { t = null; } }
                p = new Parsed(t, p.Text + "&", p.Pinned);
            }
            if (prefix.Length != 0)
                p = new Parsed(p.ClrType, prefix + p.Text, p.Pinned);

            p.Mods = mods.Count == 0 ? null : mods.ToArray();
            return p;
        }

        /// <summary>
        /// Consume a run of custom modifiers, recording them for the rebuild as well as rendering
        /// them for the text dump. An unresolvable modifier is recorded with a null type so the
        /// caller can warn about it rather than silently emitting a slot with fewer modifiers than
        /// the original had.
        /// </summary>
        private static void ReadCustomMods(byte[] sig, ref int pos, SigContext ctx,
                                           StringBuilder prefix, List<CModEntry> mods)
        {
            while (pos < sig.Length && (sig[pos] == ET_CMOD_REQD || sig[pos] == ET_CMOD_OPT))
            {
                byte b = sig[pos++];
                bool required = b == ET_CMOD_REQD;
                int coded = ReadCompressedUInt(sig, ref pos);
                Type mod = (ctx != null && ctx.Scope != null) ? ctx.Scope.ResolveSigTypeToken(coded) : null;
                if (mods != null)
                    mods.Add(new CModEntry(required, mod));
                if (prefix != null)
                {
                    prefix.Append(required ? "modreq(" : "modopt(")
                          .Append(mod != null ? DynamicScopeResolver.FormatType(mod)
                                              : DynamicScopeResolver.DescribeSigTypeToken(coded))
                          .Append(") ");
                }
            }
        }

        // ----------------------------------------------------------------- parser

        private static Parsed ParseLocal(byte[] sig, ref int pos, SigContext ctx)
        {
            var prefix = new StringBuilder();
            var mods = new List<CModEntry>();
            bool pinned = false;

            // custom modifiers / pinned may precede the actual type, in any order
            // (ECMA-335 II.23.2.6: "( Constraint | CustomMod )*")
            while (pos < sig.Length)
            {
                byte b = sig[pos];
                if (b == ET_CMOD_REQD || b == ET_CMOD_OPT)
                {
                    ReadCustomMods(sig, ref pos, ctx, prefix, mods);
                }
                else if (b == ET_PINNED)
                {
                    pos++;
                    pinned = true;
                    prefix.Append("pinned ");
                }
                else break;
            }

            bool byRef = false;
            if (pos < sig.Length && sig[pos] == ET_BYREF) { pos++; byRef = true; }

            Parsed p = ParseType(sig, ref pos, ctx);

            // ET_PINNED can appear either in the modifier run above or as a wrapper element inside
            // ParseType, so take it from both.
            pinned |= p.Pinned;

            if (byRef)
            {
                Type t = p.ClrType;
                if (t != null) { try { t = t.MakeByRefType(); } catch { t = null; } }
                p = new Parsed(t, p.Text + "&", pinned);
            }

            if (prefix.Length != 0)
                p = new Parsed(p.ClrType, prefix + p.Text, pinned);

            p.Pinned = pinned;
            if (p.Mods == null && mods.Count != 0)
                p.Mods = mods.ToArray();
            return p;
        }

        /// <summary>
        /// Parse exactly one Type element, always consuming precisely its operand bytes.
        /// Throws <see cref="SigFormatException"/> for element types whose length we cannot
        /// determine — aborting is correct, because guessing desynchronises the rest of the blob.
        /// </summary>
        private static Parsed ParseType(byte[] sig, ref int pos, SigContext ctx)
        {
            if (pos >= sig.Length) throw new SigFormatException("unexpected end of signature");
            byte et = sig[pos++];
            switch (et)
            {
                case ET_VOID: return Parsed.Of(typeof(void));
                case ET_BOOL: return Parsed.Of(typeof(bool));
                case ET_CHAR: return Parsed.Of(typeof(char));
                case ET_I1: return Parsed.Of(typeof(sbyte));
                case ET_U1: return Parsed.Of(typeof(byte));
                case ET_I2: return Parsed.Of(typeof(short));
                case ET_U2: return Parsed.Of(typeof(ushort));
                case ET_I4: return Parsed.Of(typeof(int));
                case ET_U4: return Parsed.Of(typeof(uint));
                case ET_I8: return Parsed.Of(typeof(long));
                case ET_U8: return Parsed.Of(typeof(ulong));
                case ET_R4: return Parsed.Of(typeof(float));
                case ET_R8: return Parsed.Of(typeof(double));
                case ET_STRING: return Parsed.Of(typeof(string));
                case ET_OBJECT: return Parsed.Of(typeof(object));
                case ET_I: return Parsed.Of(typeof(IntPtr));
                case ET_U: return Parsed.Of(typeof(UIntPtr));
                case ET_TYPEDBYREF: return Parsed.Of(typeof(TypedReference));

                // ---------------------------------------------------------------- v2.4 (fix M)
                // CMOD_REQD / CMOD_OPT are legal INSIDE a Type, not just in the leading
                // ( Constraint | CustomMod )* run — see the class remarks and ECMA-335 II.23.2.12.
                // dnlib's own SignatureReader.ReadType handles them as ordinary cases of the same
                // recursion, which is what makes `SZARRAY CMOD_OPT X I4` readable there and what
                // made it a whole-signature abort here before this fix.
                //
                // The modifier cannot ride on a managed Type, so it is dropped from the rebuilt
                // signature — but it is recorded, so the drop is visible in the warnings block.
                case ET_CMOD_REQD:
                case ET_CMOD_OPT:
                    {
                        bool required = et == ET_CMOD_REQD;
                        int coded = ReadCompressedUInt(sig, ref pos);
                        Type mod = (ctx != null && ctx.Scope != null) ? ctx.Scope.ResolveSigTypeToken(coded) : null;
                        string modText = mod != null
                            ? DynamicScopeResolver.FormatType(mod)
                            : DynamicScopeResolver.DescribeSigTypeToken(coded);

                        Parsed inner = ParseType(sig, ref pos, ctx);

                        if (ctx != null)
                        {
                            ctx.Note("a nested " + (required ? "modreq(" : "modopt(") + modText +
                                     ") could not be carried into the rebuilt signature and was " +
                                     "dropped; the rebuilt type is NOT exact");
                        }

                        // The TYPE survives; only the modifier is lost.
                        return new Parsed(inner.ClrType,
                            (required ? "modreq(" : "modopt(") + modText + ") " + inner.Text,
                            inner.Pinned);
                    }

                case ET_BYREF:
                    {
                        Parsed e = ParseType(sig, ref pos, ctx);
                        return new Parsed(Safe(e.ClrType, t => t.MakeByRefType()), e.Text + "&");
                    }

                case ET_PTR:
                    {
                        Parsed e = ParseType(sig, ref pos, ctx);
                        return new Parsed(Safe(e.ClrType, t => t.MakePointerType()), e.Text + "*");
                    }

                case ET_SZARRAY:
                    {
                        Parsed e = ParseType(sig, ref pos, ctx);
                        return new Parsed(Safe(e.ClrType, t => t.MakeArrayType()), e.Text + "[]");
                    }

                case ET_PINNED:
                    {
                        Parsed e = ParseType(sig, ref pos, ctx);
                        return new Parsed(e.ClrType, "pinned " + e.Text, true);
                    }

                // ELEMENT_TYPE_INTERNAL: a native-int type handle embedded directly. Only
                // reflection-emit produces this, and it only means anything in-process.
                case ET_INTERNAL:
                    {
                        IntPtr handle = ReadNativeInt(sig, ref pos);
                        Type t = TypeFromHandle(handle);
                        return new Parsed(t, t != null
                            ? DynamicScopeResolver.FormatType(t)
                            : "internal(0x" + handle.ToInt64().ToString("X") + ")");
                    }

                // GENERICINST <type> <argc> <arg>...
                // The <type> is a full nested element type, NOT "kind byte + compressed token".
                case ET_GENERICINST:
                    {
                        Parsed def = ParseType(sig, ref pos, ctx);
                        int argc = ReadCompressedUInt(sig, ref pos);
                        if (argc < 0 || argc > MaxCount)
                            throw new SigFormatException("implausible generic argument count " + argc);
                        var args = new Parsed[argc];
                        for (int i = 0; i < argc; i++)
                            args[i] = ParseType(sig, ref pos, ctx);

                        var sb = new StringBuilder();
                        sb.Append(def.Text).Append('<');
                        for (int i = 0; i < argc; i++)
                        {
                            if (i != 0) sb.Append(", ");
                            sb.Append(args[i].Text);
                        }
                        sb.Append('>');

                        Type built = null;
                        if (def.ClrType != null)
                        {
                            var argTypes = new Type[argc];
                            bool ok = true;
                            for (int i = 0; i < argc; i++)
                            {
                                if (args[i].ClrType == null) { ok = false; break; }
                                argTypes[i] = args[i].ClrType;
                            }
                            if (ok)
                            {
                                try
                                {
                                    Type def2 = def.ClrType.IsGenericTypeDefinition
                                        ? def.ClrType
                                        : (def.ClrType.IsGenericType ? def.ClrType.GetGenericTypeDefinition() : def.ClrType);
                                    built = def2.MakeGenericType(argTypes);
                                }
                                catch { built = null; }
                            }
                        }
                        return new Parsed(built, sb.ToString());
                    }

                // ARRAY <type> <rank> <numSizes> <size>... <numLoBounds> <loBound>...
                case ET_ARRAY:
                    {
                        Parsed e = ParseType(sig, ref pos, ctx);
                        int rank = ReadCompressedUInt(sig, ref pos);
                        if (rank < 0 || rank > 32)
                            throw new SigFormatException("implausible array rank " + rank);
                        int numSizes = ReadCompressedUInt(sig, ref pos);
                        if (numSizes < 0 || numSizes > MaxCount)
                            throw new SigFormatException("implausible array size count " + numSizes);
                        for (int i = 0; i < numSizes; i++) ReadCompressedUInt(sig, ref pos);
                        int numLo = ReadCompressedUInt(sig, ref pos);
                        if (numLo < 0 || numLo > MaxCount)
                            throw new SigFormatException("implausible array lower-bound count " + numLo);
                        for (int i = 0; i < numLo; i++) ReadCompressedInt(sig, ref pos);

                        Type t = null;
                        if (e.ClrType != null && rank >= 1)
                        {
                            // rank 1 with explicit bounds is a "vector-like" MDArray; MakeArrayType(1)
                            // is the correct .NET representation for it.
                            try { t = e.ClrType.MakeArrayType(rank); } catch { t = null; }
                        }
                        return new Parsed(t, e.Text + "[" + new string(',', Math.Max(0, rank - 1)) + "]");
                    }

                // Generic parameters cannot appear in a DynamicMethod's own locals (a DynamicMethod
                // is never generic), but consume the operand correctly if we ever see one.
                case ET_VAR:
                    {
                        int n = ReadCompressedUInt(sig, ref pos);
                        return new Parsed(null, "!" + n);
                    }
                case ET_MVAR:
                    {
                        int n = ReadCompressedUInt(sig, ref pos);
                        return new Parsed(null, "!!" + n);
                    }

                // Metadata form: a compressed TypeDefOrRefEncoded coded index. NOT a rare fallback:
                // a signature hand-built for DynamicILInfo.SetLocalSignature() normally lands here.
                case ET_CLASS:
                case ET_VALUETYPE:
                    {
                        int coded = ReadCompressedUInt(sig, ref pos);
                        Type t = (ctx != null && ctx.Scope != null) ? ctx.Scope.ResolveSigTypeToken(coded) : null;
                        if (t != null)
                            return new Parsed(t, DynamicScopeResolver.FormatType(t));
                        return new Parsed(null,
                            (et == ET_VALUETYPE ? "valuetype " : "class ") +
                            DynamicScopeResolver.DescribeSigTypeToken(coded));
                    }

                // FNPTR is followed by a complete MethodDefSig; skip it precisely.
                case ET_FNPTR:
                    {
                        SkipMethodSig(sig, ref pos, ctx);
                        return new Parsed(typeof(IntPtr), "method-pointer");
                    }

                default:
                    // Unknown element type: its operand length is unknown, so continuing would
                    // desynchronise everything after it. Abort loudly instead.
                    throw new SigFormatException(
                        "unsupported element type 0x" + et.ToString("X2") + " at offset " + (pos - 1));
            }
        }

        /// <summary>Consume a MethodDefSig/MethodRefSig (used as the FNPTR operand).</summary>
        private static void SkipMethodSig(byte[] sig, ref int pos, SigContext ctx)
        {
            if (pos >= sig.Length) throw new SigFormatException("truncated fnptr signature");
            byte callConv = sig[pos++];
            if ((callConv & 0x10) != 0)          // GENERIC
                ReadCompressedUInt(sig, ref pos); // generic parameter count
            int paramCount = ReadCompressedUInt(sig, ref pos);
            if (paramCount < 0 || paramCount > MaxCount)
                throw new SigFormatException("implausible fnptr parameter count " + paramCount);
            SkipParamOrRet(sig, ref pos, ctx);         // return type
            for (int i = 0; i < paramCount; i++)
            {
                if (pos < sig.Length && sig[pos] == ET_SENTINEL) pos++; // vararg sentinel
                SkipParamOrRet(sig, ref pos, ctx);
            }
        }

        private static void SkipParamOrRet(byte[] sig, ref int pos, SigContext ctx)
        {
            while (pos < sig.Length && (sig[pos] == ET_CMOD_REQD || sig[pos] == ET_CMOD_OPT))
            {
                pos++;
                ReadCompressedUInt(sig, ref pos);
            }
            if (pos < sig.Length && sig[pos] == ET_BYREF) pos++;
            if (pos < sig.Length && sig[pos] == ET_TYPEDBYREF) { pos++; return; }
            if (pos < sig.Length && sig[pos] == ET_VOID) { pos++; return; }
            ParseType(sig, ref pos, ctx);
        }

        private static Type Safe(Type t, Func<Type, Type> f)
        {
            if (t == null) return null;
            try { return f(t); } catch { return null; }
        }

        // ----------------------------------------------------------------- handle -> Type

        private static MethodInfo _getTypeFromHandleUnsafe;
        private static MethodInfo _runtimeTypeHandleFromIntPtr;
        private static bool _handleProbed;

        /// <summary>
        /// Convert the native-int type handle embedded by ELEMENT_TYPE_INTERNAL back to a Type.
        /// .NET Framework / older .NET Core have the internal Type.GetTypeFromHandleUnsafe;
        /// .NET 7+ has the public RuntimeTypeHandle.FromIntPtr.
        /// </summary>
        private static Type TypeFromHandle(IntPtr handle)
        {
            if (handle == IntPtr.Zero)
                return null;

            if (!_handleProbed)
            {
                _handleProbed = true;
                try
                {
                    _getTypeFromHandleUnsafe = typeof(Type).GetMethod(
                        "GetTypeFromHandleUnsafe",
                        BindingFlags.Static | BindingFlags.NonPublic,
                        null, new[] { typeof(IntPtr) }, null);
                }
                catch { }
                try
                {
                    _runtimeTypeHandleFromIntPtr = typeof(RuntimeTypeHandle).GetMethod(
                        "FromIntPtr",
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                        null, new[] { typeof(IntPtr) }, null);
                }
                catch { }
            }

            if (_getTypeFromHandleUnsafe != null)
            {
                try
                {
                    var t = (Type)_getTypeFromHandleUnsafe.Invoke(null, new object[] { handle });
                    if (t != null) return t;
                }
                catch { }
            }

            if (_runtimeTypeHandleFromIntPtr != null)
            {
                try
                {
                    var rth = (RuntimeTypeHandle)_runtimeTypeHandleFromIntPtr.Invoke(null, new object[] { handle });
                    Type t = Type.GetTypeFromHandle(rth);
                    if (t != null) return t;
                }
                catch { }
            }

            return null;
        }

        // ----------------------------------------------------------------- primitives

        private static IntPtr ReadNativeInt(byte[] sig, ref int pos)
        {
            int size = IntPtr.Size;
            if (pos + size > sig.Length) throw new SigFormatException("truncated native-int handle");
            long value = 0;
            for (int i = 0; i < size; i++)
                value |= (long)sig[pos++] << (8 * i);
            return new IntPtr(value);
        }

        // --- ECMA-335 II.23.2 compressed integers ---
        private static int ReadCompressedUInt(byte[] data, ref int pos)
        {
            if (pos >= data.Length) throw new SigFormatException("truncated compressed integer");
            byte b0 = data[pos++];
            if ((b0 & 0x80) == 0)
                return b0;
            if ((b0 & 0xC0) == 0x80)
            {
                if (pos >= data.Length) throw new SigFormatException("truncated compressed integer");
                return ((b0 & 0x3F) << 8) | data[pos++];
            }
            if (pos + 3 > data.Length) throw new SigFormatException("truncated compressed integer");
            return ((b0 & 0x1F) << 24) | (data[pos++] << 16) | (data[pos++] << 8) | data[pos++];
        }

        private static int ReadCompressedInt(byte[] data, ref int pos)
        {
            // Signed compressed int: rotate right by 1, sign-extend (ECMA-335 II.23.2).
            // (v2.4: dropped an unused `byte b0 = data[pos];` that produced a CS0219 warning.)
            int start = pos;
            if (pos >= data.Length) throw new SigFormatException("truncated compressed integer");
            int u = ReadCompressedUInt(data, ref pos);
            int width = pos - start;
            bool neg = (u & 1) != 0;
            int v = (int)((uint)u >> 1);
            if (!neg) return v;
            switch (width)
            {
                case 1: return v - 0x40;
                case 2: return v - 0x2000;
                default: return v - 0x10000000;
            }
        }

        private static string Hex(byte[] b)
        {
            var sb = new StringBuilder();
            int n = Math.Min(b.Length, 48);
            for (int i = 0; i < n; i++) sb.Append(b[i].ToString("X2", CultureInfo.InvariantCulture));
            if (b.Length > n) sb.Append("...");
            return sb.ToString();
        }
    }
}
