using System;
using System.Collections.Generic;
using System.Globalization;

namespace DynamicMethodInspector
{
    /// <summary>A runtime-independent description of one EH clause.</summary>
    internal sealed class EhClause
    {
        public const int KindCatch = 0;    // COR_ILEXCEPTION_CLAUSE_NONE
        public const int KindFilter = 1;   // COR_ILEXCEPTION_CLAUSE_FILTER
        public const int KindFinally = 2;  // COR_ILEXCEPTION_CLAUSE_FINALLY
        public const int KindFault = 4;    // COR_ILEXCEPTION_CLAUSE_FAULT

        public int Kind;
        public int TryStart;
        public int TryEnd;        // exclusive
        public int HandlerStart;
        public int HandlerEnd;    // exclusive
        public int FilterStart;   // valid when Kind == KindFilter
        public Type CatchType;    // valid when Kind == KindCatch, may be null if only a token was available
        public int CatchToken;    // dynamic-scope token when CatchType is null
    }

    /// <summary>
    /// Normalises exception-handler information out of a DynamicMethod, whichever way it was built.
    ///
    /// DynamicResolver has two construction paths and they store EH data completely differently:
    ///
    ///   * from DynamicILGenerator  -> m_exceptions is a __ExceptionInfo[] (rich, typed)
    ///   * from DynamicILInfo       -> m_exceptions is NULL and the clauses live in
    ///                                 m_exceptionHeader as a raw ECMA-335 II.25.4.5/6 EH section
    ///
    /// v1.1 only read m_exceptions, so every DynamicMethod built through DynamicILInfo — the path
    /// obfuscators and serializer generators typically take — lost all of its try/catch blocks
    /// without any warning. This class covers both.
    ///
    /// ==================== v2.4 FIX (phantom clauses) ====================
    ///
    /// v2.3 did
    ///
    ///     int handlers = nCatch &gt; 0 ? nCatch : (catchAddr != null ? catchAddr.Length : 0);
    ///
    /// __ExceptionInfo pre-allocates m_catchAddr/m_catchEndAddr/m_type/m_catchClass at length 4 and
    /// zero-fills them, so falling back to the ARRAY LENGTH when the COUNT says zero fabricates up
    /// to four all-zero clauses. Downstream they are dropped again (m_endAddr is -1 while the block
    /// is incomplete, so TryEnd is negative), but they are dropped by emitting four warnings that
    /// read "EH clause #N has negative offsets and was dropped; the method may be missing a
    /// try/catch/finally block". The entire value of the warning block rests on the analyst
    /// trusting it, and telling someone they may have lost a try/catch when they have not is worse
    /// than saying nothing. The raw text dump did not filter them at all and rendered
    /// ".try IL_0000 to IL_FFFFFFFF".
    ///
    /// The count is now believed when it is READABLE, and the array-length fallback is used only
    /// when the count field itself could not be found — which is the case the fallback was
    /// presumably written for, and the only one where guessing beats giving up.
    /// </summary>
    internal static class ExceptionInfoExtractor
    {
        /// <summary>
        /// Build the clause list. <paramref name="ehArray"/> is the __ExceptionInfo[] (may be null),
        /// <paramref name="ehHeader"/> the raw EH section bytes (may be null). Never throws.
        /// </summary>
        public static List<EhClause> Extract(Array ehArray, int ehCount, byte[] ehHeader, List<string> warnings)
        {
            var result = new List<EhClause>();

            if (ehArray != null && ehArray.Length > 0)
            {
                FromExceptionInfoArray(ehArray, ehCount, result, warnings);
                if (result.Count > 0)
                    return result;
            }

            if (ehHeader != null && ehHeader.Length > 0)
            {
                try
                {
                    FromRawSection(ehHeader, result);
                }
                catch (Exception ex)
                {
                    if (warnings != null)
                        warnings.Add("raw EH section parse failed: " + ex.Message);
                }
            }

            return result;
        }

        // ------------------------------------------------------------------ __ExceptionInfo[]

        private static void FromExceptionInfoArray(Array ehArray, int ehCount,
                                                   List<EhClause> result, List<string> warnings)
        {
            int count = ehCount >= 0 ? Math.Min(ehCount, ehArray.Length) : ehArray.Length;

            for (int i = 0; i < count; i++)
            {
                object exInfo = ehArray.GetValue(i);
                if (exInfo == null) continue;
                try
                {
                    // __ExceptionInfo: m_startAddr / m_endAddr delimit the TRY block;
                    // m_catchAddr[c] / m_catchEndAddr[c] delimit handler c;
                    // m_type[c] is the clause kind; m_filterAddr[c] the filter start.
                    int tryStart = AsInt(ReflectionUtil.GetStemField(exInfo, "startAddr"));
                    int tryEnd = AsInt(ReflectionUtil.GetStemField(exInfo, "endAddr"));
                    var catchAddr = ReflectionUtil.GetStemField(exInfo, "catchAddr") as int[];
                    var catchEnd = ReflectionUtil.GetStemField(exInfo, "catchEndAddr") as int[];
                    var filterAddr = ReflectionUtil.GetStemField(exInfo, "filterAddr") as int[];
                    var catchClass = ReflectionUtil.GetStemField(exInfo, "catchClass") as Type[];
                    var kinds = ReflectionUtil.GetStemField(exInfo, "type") as int[];

                    // ---------------------------------------------------------------- v2.4
                    // Distinguish "the count field says zero" from "the count field could not be
                    // read at all". Only the second case justifies guessing from the array length;
                    // the first means the block was never completed and has NO clauses.
                    object nCatchObj = ReflectionUtil.GetStemField(exInfo, "currentCatch");
                    bool haveCount = nCatchObj is int;
                    int nCatch = haveCount ? (int)nCatchObj : -1;

                    int handlers;
                    if (haveCount)
                    {
                        if (nCatch <= 0)
                        {
                            if (warnings != null)
                            {
                                warnings.Add("exception block #" + i.ToString(CultureInfo.InvariantCulture) +
                                             " (try at IL_" + Hex4(tryStart) + ") has no completed handler " +
                                             "— the ILGenerator opened it but never marked a catch/filter/" +
                                             "finally/fault — so no EH clause was emitted for it");
                            }
                            continue;
                        }
                        handlers = Math.Min(nCatch, catchAddr != null ? catchAddr.Length : 0);
                    }
                    else
                    {
                        handlers = catchAddr != null ? catchAddr.Length : 0;
                        if (handlers > 0 && warnings != null)
                        {
                            warnings.Add("exception block #" + i.ToString(CultureInfo.InvariantCulture) +
                                         ": the handler-count field could not be read on this runtime, " +
                                         "so the whole pre-allocated handler array was scanned; spurious " +
                                         "clauses are possible");
                        }
                    }

                    for (int c = 0; c < handlers; c++)
                    {
                        int kind = (kinds != null && c < kinds.Length) ? kinds[c] : EhClause.KindCatch;
                        int hStart = (catchAddr != null && c < catchAddr.Length) ? catchAddr[c] : 0;
                        int hEnd = (catchEnd != null && c < catchEnd.Length) ? catchEnd[c] : 0;

                        // A clause that was allocated but never completed has -1 markers; skip it
                        // rather than emitting a bogus range.
                        if (hStart < 0)
                            continue;

                        var clause = new EhClause
                        {
                            Kind = kind,
                            TryStart = tryStart,
                            TryEnd = tryEnd,
                            HandlerStart = hStart,
                            HandlerEnd = hEnd < 0 ? hStart : hEnd,
                            CatchToken = 0,
                        };

                        if (kind == EhClause.KindCatch && catchClass != null && c < catchClass.Length)
                            clause.CatchType = catchClass[c];
                        if (kind == EhClause.KindFilter && filterAddr != null && c < filterAddr.Length)
                            clause.FilterStart = filterAddr[c];

                        result.Add(clause);
                    }
                }
                catch (Exception ex)
                {
                    if (warnings != null)
                        warnings.Add("EH clause " + i + " decode error: " + ex.Message);
                }
            }
        }

        // ------------------------------------------------------------------ raw EH section

        private const byte CorILMethod_Sect_EHTable = 0x01;
        private const byte CorILMethod_Sect_FatFormat = 0x40;
        private const byte CorILMethod_Sect_MoreSects = 0x80;

        /// <summary>
        /// Parse the raw method data section(s) as handed to DynamicILInfo.SetExceptions().
        /// Layout per ECMA-335 II.25.4.5 (small) and II.25.4.6 (fat).
        /// </summary>
        private static void FromRawSection(byte[] data, List<EhClause> result)
        {
            int pos = 0;
            int guard = 0;
            while (true)
            {
                // v2.4: a malformed section chain must not be able to spin here forever.
                if (++guard > 4096)
                    return;

                // Sections are 4-byte aligned.
                pos = (pos + 3) & ~3;
                if (pos < 0 || pos + 4 > data.Length)
                    return;

                byte kind = data[pos];
                bool fat = (kind & CorILMethod_Sect_FatFormat) != 0;
                bool more = (kind & CorILMethod_Sect_MoreSects) != 0;
                bool isEh = (kind & CorILMethod_Sect_EHTable) != 0;

                int dataSize;
                int clauseStart;
                if (fat)
                {
                    dataSize = data[pos + 1] | (data[pos + 2] << 8) | (data[pos + 3] << 16);
                    clauseStart = pos + 4;
                }
                else
                {
                    dataSize = data[pos + 1];
                    clauseStart = pos + 4; // 1 byte kind + 1 byte size + 2 bytes padding
                }

                if (dataSize <= 0)
                    return;

                if (isEh)
                {
                    int clauseSize = fat ? 24 : 12;

                    // Deliberately DataSize / clauseSize, not (DataSize - 4) / clauseSize.
                    //
                    // ECMA-335 says DataSize includes the 4-byte section header, and for a
                    // conformant producer both formulas give the same answer because the division
                    // truncates (4 + n*12 over 12 == n). But this array is whatever the caller
                    // handed to DynamicILInfo.SetExceptions(), and hand-built sections routinely
                    // write DataSize = n * clauseSize with no header allowance — in which case
                    // subtracting 4 drops the LAST clause without a word.
                    //
                    // DynamicResolver.GetCodeInfo uses exactly this formula
                    // (m_exceptionHeader[1] / 12, and DataSize / 24 for fat), so this is also what
                    // the JIT will really execute. Matching the runtime beats matching the spec.
                    int n = dataSize / clauseSize;
                    for (int i = 0; i < n; i++)
                    {
                        int p = clauseStart + i * clauseSize;
                        if (p < 0 || p + clauseSize > data.Length)
                            break;
                        result.Add(fat ? ReadFatClause(data, p) : ReadSmallClause(data, p));
                    }
                }

                if (!more)
                    return;

                // v2.4: guarantee forward progress even if dataSize is nonsense.
                int next = pos + dataSize;
                if (next <= pos)
                    return;
                pos = next;
            }
        }

        private static EhClause ReadSmallClause(byte[] d, int p)
        {
            int flags = d[p] | (d[p + 1] << 8);
            int tryOff = d[p + 2] | (d[p + 3] << 8);
            int tryLen = d[p + 4];
            int hOff = d[p + 5] | (d[p + 6] << 8);
            int hLen = d[p + 7];
            int classOrFilter = ReadI4(d, p + 8);
            return MakeClause(flags, tryOff, tryLen, hOff, hLen, classOrFilter);
        }

        private static EhClause ReadFatClause(byte[] d, int p)
        {
            int flags = ReadI4(d, p);
            int tryOff = ReadI4(d, p + 4);
            int tryLen = ReadI4(d, p + 8);
            int hOff = ReadI4(d, p + 12);
            int hLen = ReadI4(d, p + 16);
            int classOrFilter = ReadI4(d, p + 20);
            return MakeClause(flags, tryOff, tryLen, hOff, hLen, classOrFilter);
        }

        private static EhClause MakeClause(int flags, int tryOff, int tryLen,
                                           int hOff, int hLen, int classOrFilter)
        {
            var c = new EhClause
            {
                Kind = flags & 0x7,
                TryStart = tryOff,
                // v2.4: saturate instead of wrapping. A hostile fat clause can carry
                // tryOff = 0x7FFFFFF0, tryLen = 0x7FFFFFF0, whose sum overflows to a NEGATIVE
                // offset; the rebuilder's "negative offsets" filter would then report a dropped
                // try/catch that never existed, which is the same false-alarm class this file
                // exists to avoid.
                TryEnd = AddSaturating(tryOff, tryLen),
                HandlerStart = hOff,
                HandlerEnd = AddSaturating(hOff, hLen),
            };
            if (c.Kind == EhClause.KindFilter)
                c.FilterStart = classOrFilter;
            else if (c.Kind == EhClause.KindCatch)
                c.CatchToken = classOrFilter; // dynamic-scope token; resolved by the caller
            return c;
        }

        private static int AddSaturating(int a, int b)
        {
            long v = (long)a + b;
            if (v > int.MaxValue) return int.MaxValue;
            if (v < int.MinValue) return int.MinValue;
            return (int)v;
        }

        private static int ReadI4(byte[] d, int p)
        {
            return d[p] | (d[p + 1] << 8) | (d[p + 2] << 16) | (d[p + 3] << 24);
        }

        private static int AsInt(object o) { return o is int ? (int)o : 0; }

        private static string Hex4(int v)
        {
            return v < 0
                ? "<invalid:" + v.ToString(CultureInfo.InvariantCulture) + ">"
                : v.ToString("X4", CultureInfo.InvariantCulture);
        }
    }
}
