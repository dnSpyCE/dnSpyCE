using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;

namespace DynamicMethodInspector
{
    /// <summary>
    /// Decodes a raw IL byte array (as produced by DynamicResolver / ILGenerator.BakeByteArray)
    /// into ILDasm-style text. The opcode table is built at runtime from
    /// <see cref="OpCodes"/>, so it always matches the host runtime exactly and needs no
    /// hand-maintained table. Token operands are resolved through a caller-supplied delegate
    /// (see <see cref="DynamicScopeResolver"/>) because DynamicMethod tokens are only meaningful
    /// inside their own DynamicScope.
    /// </summary>
    internal static class ILDisassembler
    {
        // opcode.Value (short) -> OpCode. Two-byte opcodes are keyed by their (negative) short value,
        // matching how we recompute the key below, so lookups line up with the framework.
        private static readonly Dictionary<short, OpCode> OpCodeMap = BuildOpCodeMap();

        private static Dictionary<short, OpCode> BuildOpCodeMap()
        {
            var map = new Dictionary<short, OpCode>();
            foreach (FieldInfo f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                if (f.FieldType == typeof(OpCode))
                {
                    var oc = (OpCode)f.GetValue(null);
                    map[oc.Value] = oc;
                }
            }
            return map;
        }

        /// <param name="il">Raw method IL (no method header — just the code stream).</param>
        /// <param name="resolveToken">
        /// Maps a metadata/dynamic token (as embedded in the stream) to a display string.
        /// Used for all token operand kinds including InlineString (ldstr).
        /// </param>
        public static string Disassemble(byte[] il, Func<int, string> resolveToken)
        {
            if (il == null)
                return "// <null IL>";
            var sb = new StringBuilder();
            int pos = 0;

            while (pos < il.Length)
            {
                int instrStart = pos;

                // --- read opcode (1 byte, or 0xFE + second byte) ---
                byte b = il[pos++];
                short key;
                if (b == 0xFE)
                {
                    if (pos >= il.Length) { EmitRawByte(sb, instrStart, b); break; }
                    byte b2 = il[pos++];
                    key = unchecked((short)(0xFE00 | b2));
                }
                else
                {
                    key = unchecked((short)b);
                }

                OpCode op;
                if (!OpCodeMap.TryGetValue(key, out op))
                {
                    EmitRawByte(sb, instrStart, b);
                    pos = instrStart + 1; // resync one byte at a time
                    continue;
                }

                sb.Append("IL_").Append(instrStart.ToString("X4", CultureInfo.InvariantCulture)).Append(": ");
                sb.Append(op.Name);

                // --- operand ---
                try
                {
                    switch (op.OperandType)
                    {
                        case OperandType.InlineNone:
                            break;

                        case OperandType.ShortInlineI:
                            Need(il, pos, 1);
                            sb.Append(' ').Append(((sbyte)il[pos]).ToString(CultureInfo.InvariantCulture));
                            pos += 1;
                            break;

                        case OperandType.ShortInlineVar:
                            Need(il, pos, 1);
                            sb.Append(' ').Append(il[pos].ToString(CultureInfo.InvariantCulture));
                            pos += 1;
                            break;

                        case OperandType.InlineVar:
                            Need(il, pos, 2);
                            sb.Append(' ').Append(BitConverter.ToUInt16(il, pos).ToString(CultureInfo.InvariantCulture));
                            pos += 2;
                            break;

                        case OperandType.InlineI:
                            Need(il, pos, 4);
                            sb.Append(' ').Append(BitConverter.ToInt32(il, pos).ToString(CultureInfo.InvariantCulture));
                            pos += 4;
                            break;

                        case OperandType.InlineI8:
                            Need(il, pos, 8);
                            sb.Append(' ').Append(BitConverter.ToInt64(il, pos).ToString(CultureInfo.InvariantCulture));
                            pos += 8;
                            break;

                        case OperandType.ShortInlineR:
                            Need(il, pos, 4);
                            sb.Append(' ').Append(BitConverter.ToSingle(il, pos).ToString("R", CultureInfo.InvariantCulture));
                            pos += 4;
                            break;

                        case OperandType.InlineR:
                            Need(il, pos, 8);
                            sb.Append(' ').Append(BitConverter.ToDouble(il, pos).ToString("R", CultureInfo.InvariantCulture));
                            pos += 8;
                            break;

                        case OperandType.ShortInlineBrTarget:
                            {
                                Need(il, pos, 1);
                                int delta = (sbyte)il[pos];
                                pos += 1;
                                int target = pos + delta;
                                sb.Append(" IL_").Append(target.ToString("X4", CultureInfo.InvariantCulture));
                            }
                            break;

                        case OperandType.InlineBrTarget:
                            {
                                Need(il, pos, 4);
                                int delta = BitConverter.ToInt32(il, pos);
                                pos += 4;
                                int target = pos + delta;
                                sb.Append(" IL_").Append(target.ToString("X4", CultureInfo.InvariantCulture));
                            }
                            break;

                        case OperandType.InlineSwitch:
                            {
                                Need(il, pos, 4);
                                int n = BitConverter.ToInt32(il, pos);
                                pos += 4;

                                // v2.4.1: the rebuild path validates this count before it allocates
                                // (see AssemblyRebuilder.DecodeIL, fix C); the TEXT path did not, so
                                // the same hostile operand surfaced here as a raw framework message
                                // ("Destination array is not long enough...") that says nothing
                                // about what the IL actually contained. Report it in the same terms
                                // the rebuild path uses.
                                long need = (long)n * 4L;
                                if (n < 0 || need > (long)(il.Length - pos))
                                {
                                    sb.Append("  /* declares ")
                                      .Append(n.ToString(CultureInfo.InvariantCulture))
                                      .Append(" case(s), which needs ")
                                      .Append(need.ToString(CultureInfo.InvariantCulture))
                                      .Append(" byte(s), but only ")
                                      .Append((il.Length - pos).ToString(CultureInfo.InvariantCulture))
                                      .Append(" byte(s) of IL remain - operand is truncated or hostile */");
                                    pos = il.Length;
                                    break;
                                }

                                int baseAfter = pos + 4 * n;
                                sb.Append(" (");
                                for (int i = 0; i < n; i++)
                                {
                                    int d = BitConverter.ToInt32(il, pos);
                                    pos += 4;
                                    if (i != 0) sb.Append(", ");
                                    sb.Append("IL_").Append((baseAfter + d).ToString("X4", CultureInfo.InvariantCulture));
                                }
                                sb.Append(')');
                            }
                            break;

                        case OperandType.InlineString:
                        case OperandType.InlineType:
                        case OperandType.InlineMethod:
                        case OperandType.InlineField:
                        case OperandType.InlineTok:
                        case OperandType.InlineSig:
                            {
                                Need(il, pos, 4);
                                int token = BitConverter.ToInt32(il, pos);
                                pos += 4;
                                string text = SafeResolve(resolveToken, token);
                                sb.Append(' ').Append(text)
                                  .Append("  /* token 0x").Append(token.ToString("X8", CultureInfo.InvariantCulture)).Append(" */");
                            }
                            break;

                        default:
                            // InlinePhi (obsolete) and anything unforeseen land here.
                            sb.Append("  /* unhandled operand ").Append(op.OperandType).Append(" */");
                            pos = il.Length; // give up cleanly
                            break;
                    }
                }
                catch (Exception ex)
                {
                    sb.Append("  /* operand decode error: ").Append(ex.Message).Append(" */");
                    pos = il.Length;
                }

                sb.Append('\n');
            }

            return sb.ToString();
        }

        /// <summary>
        /// v2.4.1: name the shortfall instead of letting a framework exception ("Destination array
        /// is not long enough...", "Index was outside the bounds of the array") reach the reader.
        /// The caller's catch turns this into an inline `/* operand decode error: ... */` comment.
        /// </summary>
        private static void Need(byte[] il, int pos, int count)
        {
            if (pos < 0 || count < 0 || pos + count > il.Length)
                throw new InvalidOperationException(
                    "the IL stream ends in the middle of an operand at IL_" +
                    (pos < 0 ? 0 : pos).ToString("X4", CultureInfo.InvariantCulture) +
                    " (needed " + count.ToString(CultureInfo.InvariantCulture) +
                    " more byte(s), " + (il.Length - pos).ToString(CultureInfo.InvariantCulture) +
                    " available)");
        }

        private static void EmitRawByte(StringBuilder sb, int offset, byte b)
        {
            sb.Append("IL_").Append(offset.ToString("X4", CultureInfo.InvariantCulture))
              .Append(": .byte 0x").Append(b.ToString("X2", CultureInfo.InvariantCulture)).Append('\n');
        }

        private static string SafeResolve(Func<int, string> resolveToken, int token)
        {
            if (resolveToken == null)
                return "0x" + token.ToString("X8", CultureInfo.InvariantCulture);
            try { return resolveToken(token) ?? ("0x" + token.ToString("X8", CultureInfo.InvariantCulture)); }
            catch (Exception ex) { return "<resolve error: " + ex.Message + ">"; }
        }
    }
}
