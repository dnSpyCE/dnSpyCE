using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

using dnlib.DotNet;

using dnSpy.Contracts.App;
using dnSpy.Contracts.Documents;
using dnSpy.Contracts.Documents.Tabs;
using dnSpy.Contracts.Documents.TreeView;
using dnSpy.Contracts.Menus;
using dnSpy.Contracts.Output;
using dnSpy.Contracts.Text;
using dnSpy.Contracts.ToolWindows.App;

using dnSpy.Contracts.Debugger;
using dnSpy.Contracts.Debugger.CallStack;
using dnSpy.Contracts.Debugger.Evaluation;

namespace DynamicMethodInspector.DnSpyExtension
{
    /// <summary>
    /// The one-click command: right-click a DynamicMethod (or a delegate built from one) in the
    /// Locals / Autos / Watch / Static Fields window, and this func-evals the extractor inside the
    /// debuggee, reads the rebuilt assembly straight out of the debuggee's heap, and opens it in
    /// dnSpy — giving you the IL and the decompiled C# through dnSpy's normal pipeline.
    ///
    /// ==================== v2.0: NOTHING TOUCHES THE DISK ====================
    ///
    /// v1.x had the debuggee write a .dll to %TEMP% and handed dnSpy the path. That is two disk
    /// round-trips for data that never needs to be a file, and it leaves artefacts behind that
    /// endpoint protection products take an interest in.
    ///
    /// The rebuild still has to happen in the debuggee — a DynamicMethod's tokens index a private
    /// DynamicScope that only resolves in the process that created it — so the question was never
    /// "can dnSpy rebuild it locally" but "how do the bytes get back". Two halves, both of which
    /// dnSpy already answers:
    ///
    ///   1. Getting the bytes across. DbgValue.RawValue only carries primitives and strings, but
    ///      DbgValue.GetRawAddressValue(onlyDataAddress: true) returns the address and length of a
    ///      byte[]'s element data, and DbgProcess.ReadMemory reads it. This is exactly how dnSpy's
    ///      own "Save" command in the Locals window writes a byte[] out; we read into a buffer
    ///      instead of a FileStream.
    ///
    ///   2. Loading them without a file. DynamicMethodDocument wraps the bytes in a PEImage and a
    ///      ModuleDefMD, using dnSpy's own assembly resolver for reference resolution.
    ///
    /// ==================== THE FIX FOR THE SILENT NO-OP ====================
    ///
    /// v1.x also had a real bug here, independent of all of the above. It did:
    ///
    ///     var doc  = documentService.TryGetOrCreate(info);
    ///     var node = documentTreeView.FindNode(doc);
    ///     if (node is not null) tabService.FollowReference(node, newTab: false);
    ///
    /// TryGetOrCreate -> GetOrAdd -> NotifyDocumentAdded -> CallCollectionChanged(delayLoad: true),
    /// and the dispatcher installed by DocumentTreeView.SetDispatcher(AddAction) posts that with
    /// Dispatcher.BeginInvoke at Background priority. The tree node therefore does not exist yet
    /// when FindNode runs on the same call stack, FindNode returns null, the null check swallows
    /// it, and the command completes having loaded the assembly into the tree but opened nothing.
    ///
    /// We take the deterministic route instead of the delayed one: IDsDocumentService.ForceAdd
    /// with delayLoad: false runs CallCollectionChanged synchronously, so DocumentTreeView has
    /// created and inserted the node by the time ForceAdd returns and FindNode is guaranteed to
    /// succeed. That also lets us navigate to the rebuilt MethodDef itself rather than dropping
    /// the user on the assembly node.
    ///
    /// ==================== v2.4: THE EXTRACTION NO LONGER FREEZES dnSpy ====================
    ///
    /// This command is invoked from a WPF context menu, i.e. on the UI thread, and v2.3 did the
    /// whole extraction inline. Every step of that is synchronous and blocking:
    ///
    ///     DbgLanguage.ExpressionEvaluator.Evaluate
    ///       -> DbgEngineExpressionEvaluatorImpl.Evaluate                            (dnSpy 6.6.0)
    ///          -> if (!dispatcher.CheckAccess()) dispatcher2.TryInvokeRethrow(...)
    ///             -> DbgDotNetDispatcher.TryInvoke -> Invoke&lt;T&gt;   "Executes code on the
    ///                dispatcher thread" and returns its result — a blocking hand-off.
    ///
    /// With a 30 s warm-up, a 60 s extraction and a 60 s file-transport fallback, the worst case
    /// was about 150 seconds of a completely unresponsive dnSpy with no progress indication and no
    /// way to cancel. A cold Assembly.LoadFile + dnlib JIT inside the debuggee is a seconds-scale
    /// operation even when everything works, so this was not a theoretical risk.
    ///
    /// What moved and what did not:
    ///   * DbgCallStackService.Frames is a lock-protected snapshot (DbgCallStackServiceImpl.cs:52)
    ///     and DbgLanguageService/DbgLanguage.CreateContext do their own marshalling, so the
    ///     evaluation itself is safe to drive from a worker thread.
    ///   * DbgEvaluationContext.Close() and DbgValue.Close() both route through
    ///     DbgManager.Close(DbgObject), which posts to the debugger dispatcher
    ///     (DbgManagerImpl.cs:1189), so cleanup is thread-safe too.
    ///   * Everything that touches WPF — the document tree, the Output window, message boxes, the
    ///     clipboard and the status bar — must come back to the UI thread, and does.
    /// </summary>
    [ExportMenuItem(
        Header = "View DynamicMethod IL + C#",
        Group = MenuConstants.GROUP_CTX_DBG_VARIABLES_WINDOW_VALUES,
        Order = 1000)]
    sealed class OpenDynamicMethodCommand : DynamicMethodCtxMenuCommand
    {
        // dnSpy's default func-eval timeout is 1 second (DbgLanguage.DefaultFuncEvalTimeout).
        // The extraction does real work in the debuggee — reflect over runtime internals, build a
        // module with dnlib, serialise a PE image — which does not fit in 1 second on a cold
        // start. Passing `default` to CreateContext silently accepts that 1 second, and CorDebug
        // then Aborts/RudeAborts the evaluation. So we always pass an explicit, generous timeout,
        // and we warm the engine up in a separate evaluation first.
        static readonly TimeSpan WarmupTimeout = TimeSpan.FromSeconds(30);
        static readonly TimeSpan ExtractTimeout = TimeSpan.FromSeconds(60);

        // ---- func-eval options -----------------------------------------------------------------
        //
        // NOT DbgEvaluationContextOptions.None. Both engines dnSpy ships map None to
        // CreateEval(suspendOtherThreads: true), i.e. every other managed thread in the debuggee
        // stays frozen for the whole evaluation. Our payload's first act is Assembly.LoadFile,
        // which takes the loader lock, and it then allocates heavily inside dnlib. If any of the
        // frozen threads is holding the loader lock — or any lock those allocations need — the
        // evaluation deadlocks until the timeout expires and CorDebug issues an Abort/RudeAbort.
        // dnSpy's own documentation on RunAllThreads describes exactly this failure:
        //
        //   "Usually only one thread is run, but that can lead to a deadlock if the thread calls a
        //    suspended thread or if it tries to acquire a lock owned by a suspended thread."
        //
        // The trade-off is real and worth stating: with RunAllThreads the debuggee's other threads
        // keep running while we extract, so its state advances underneath us. That is acceptable
        // for this specific job — a DynamicMethod's IL is fixed once it has been emitted, so what
        // we read cannot change while we read it — and it is a far better failure mode than a hung,
        // rudely aborted evaluation. It also pairs with the engine's ThreadStatic guard on the
        // dnlib AssemblyResolve hook, which exists precisely so those still-running threads are
        // unaffected by us.
        const DbgEvaluationContextOptions EvalContextOptions =
            DbgEvaluationContextOptions.RunAllThreads;

        /// <summary>
        /// Sanity ceiling on the transferred buffer. A rebuilt single-method assembly is a few KB.
        /// int.MaxValue alone is not a real guard: if GetArrayAddress ever miscomputes a length we
        /// would try to allocate up to 2 GB before discovering the data is nonsense.
        /// </summary>
        const int MaxTransferBytes = 64 * 1024 * 1024;

        readonly Lazy<DbgCallStackService> callStackService;
        readonly Lazy<DbgLanguageService> languageService;
        readonly Lazy<IDocumentTabService> documentTabService;
        readonly Lazy<IOutputService> outputService;
        readonly Lazy<IDsToolWindowService> toolWindowService;
        readonly IAppWindow appWindow;
        readonly IMessageBoxService messageBoxService;

        /// <summary>
        /// One extraction at a time. Two concurrent func-evals against the same paused process is
        /// not a thing we want to find out about the hard way, and the second click would in any
        /// case just queue behind the first inside the debugger dispatcher.
        /// </summary>
        static int running;

        [ImportingConstructor]
        OpenDynamicMethodCommand(
            Lazy<DbgCallStackService> callStackService,
            Lazy<DbgLanguageService> languageService,
            Lazy<IDocumentTabService> documentTabService,
            Lazy<IOutputService> outputService,
            Lazy<IDsToolWindowService> toolWindowService,
            IAppWindow appWindow,
            IMessageBoxService messageBoxService)
        {
            this.callStackService = callStackService;
            this.languageService = languageService;
            this.documentTabService = documentTabService;
            this.outputService = outputService;
            this.toolWindowService = toolWindowService;
            this.appWindow = appWindow;
            this.messageBoxService = messageBoxService;
        }

        public override bool IsEnabled(DynamicMethodCtxMenuContext context) => running == 0;

        // ---- UI thread: validate, hand off, return immediately ----------------------------------

        public override void Execute(DynamicMethodCtxMenuContext context)
        {
            string enginePath = GetEnginePath();
            if (!File.Exists(enginePath))
            {
                messageBoxService.Show(
                    "The in-debuggee engine was not found:" + Environment.NewLine + Environment.NewLine +
                    enginePath + Environment.NewLine + Environment.NewLine +
                    "Build DynamicMethodDumper.csproj and place DynamicMethodDumper.dll and dnlib.dll " +
                    "next to this extension's .x.dll.",
                    MsgBoxButton.OK, appWindow.MainWindow);
                return;
            }

            // Grab everything that identifies WHAT to extract while we are still on the UI thread
            // and the user's selection is unambiguous.
            var frame = callStackService.Value.ActiveFrame;
            if (frame is null)
            {
                ReportFailure(enginePath, context.Node.Expression,
                              "no active stack frame (is the process paused?)");
                return;
            }

            string expression = context.Node.Expression;
            string extractExpr = BuildExtractExpression(enginePath, expression);
            DbgRuntime runtime = frame.Runtime;
            DbgProcess process = runtime.Process;
            DbgLanguage language = languageService.Value.GetCurrentLanguage(runtime.RuntimeKindGuid);

            if (Interlocked.CompareExchange(ref running, 1, 0) != 0)
            {
                messageBoxService.Show(
                    "A DynamicMethod extraction is already running. Wait for it to finish first.",
                    MsgBoxButton.OK, appWindow.MainWindow);
                return;
            }

            Dispatcher uiDispatcher = appWindow.MainWindow.Dispatcher;
            IAppStatusBar statusBar = appWindow.StatusBar;
            statusBar.Open();
            statusBar.Show("Extracting DynamicMethod '" + expression + "' from the debuggee...");

            // ---- off the UI thread from here ----
            Task.Run(() =>
            {
                DmiFrame? result = null;
                string? error = null;
                try
                {
                    result = Extract(language, frame, enginePath, expression, extractExpr, out error);
                }
                catch (Exception ex)
                {
                    error = ex.GetType().Name + ": " + ex.Message;
                }

                DmiFrame? captured = result;
                string? capturedError = error;

                uiDispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
                {
                    try
                    {
                        try { statusBar.Close(); } catch { }
                        Complete(captured, capturedError, enginePath, expression, process);
                    }
                    finally
                    {
                        Volatile.Write(ref running, 0);
                    }
                }));
            });
        }

        /// <summary>UI thread. Present whatever the worker produced.</summary>
        void Complete(DmiFrame? frame, string? error, string enginePath, string expression,
                      DbgProcess process)
        {
            if (frame is not null)
            {
                switch (frame.Value.Kind)
                {
                    case KindAssembly:
                        OpenAssembly(frame.Value, process);
                        return;

                    case KindIlText:
                    case KindError:
                        // The rebuild wasn't possible (calli / vararg / nested DynamicMethod) or
                        // failed outright; the payload text explains which, in its header.
                        ShowText(frame.Value);
                        return;
                }
                error = "the debuggee returned an unrecognised frame kind (" + frame.Value.Kind + ")";
            }

            ReportFailure(enginePath, expression, error);
        }

        /// <summary>UI thread. Hand the user an expression they can run themselves.</summary>
        void ReportFailure(string enginePath, string expression, string? error)
        {
            // Deliberately the PATH expression, not extractExpr. A Watch row showing "byte[10496]"
            // gives a human nothing to act on; a file path does. The byte[] transport exists so the
            // extension can skip the disk, and there is no extension in the loop here.
            string manualExpr = BuildExtractPathExpression(enginePath, expression);
            bool copied = false;
            try { Clipboard.SetText(manualExpr); copied = true; } catch { }

            messageBoxService.Show(
                "Couldn't extract the DynamicMethod automatically." + Environment.NewLine +
                (string.IsNullOrEmpty(error) ? "" : Environment.NewLine + "Reason: " + error + Environment.NewLine) +
                Environment.NewLine +
                "Make sure the process is paused at a breakpoint and the selected value really is a " +
                "DynamicMethod or a delegate created from one." + Environment.NewLine + Environment.NewLine +
                (copied
                    ? "An extraction expression has been copied to your clipboard. Paste it into the " +
                      "Watch window (Debug > Windows > Watch) and press Enter; the value of that row " +
                      "is the path of a file the debuggee writes (.dll to open in dnSpy, or .il text)."
                    : "Extraction expression:" + Environment.NewLine + manualExpr),
                MsgBoxButton.OK, appWindow.MainWindow);
        }

        // ---- run the extraction in the debuggee (WORKER THREAD) ---------------------------------

        /// <summary>
        /// Two evaluations: a cheap warm-up (load + JIT the engine and dnlib) then the real call.
        ///
        /// Runs on a worker thread since v2.4. Nothing in here touches WPF.
        /// </summary>
        DmiFrame? Extract(DbgLanguage language, DbgStackFrame frame, string enginePath,
                          string valueExpression, string extractExpr, out string? error)
        {
            error = null;

            var cancellationToken = CancellationToken.None;

            // ---- pass 1: warm up ----
            // The result is no longer discarded: Dumper.Warmup returns "<version>!<error>" when
            // dnlib could not be loaded, and knowing that now saves the user a 60-second wait for
            // a failure that is already certain.
            string? warm = Evaluate<string>(language, frame, BuildWarmupExpression(enginePath),
                                            WarmupTimeout, cancellationToken, ReadString, out _, out _);
            if (warm is not null && warm.IndexOf('!') >= 0)
            {
                error = "the in-debuggee engine could not start: " + warm.Substring(warm.IndexOf('!') + 1);
                return null;
            }

            // ---- pass 2: the real extraction ----
            byte[]? bytes = Evaluate<byte[]>(language, frame, extractExpr, ExtractTimeout,
                                             cancellationToken, ReadByteArray, out bool evaluated,
                                             out error);
            if (bytes is not null)
            {
                var parsed = DmiFrame.TryParse(bytes);
                if (parsed is not null)
                    return parsed;

                // v2.4: DbgProcess.ReadMemory is `void` and NEVER reports a failure — a failed
                // ReadProcessMemory is zero-filled instead (DbgProcessImpl.cs:311-345). So an
                // all-zero buffer is the signature of a read that did not happen, and saying
                // "not a DMI1 frame" would point the user at the wire format instead.
                error = IsAllZero(bytes)
                    ? "read " + bytes.Length + " bytes from the debuggee and every one of them was " +
                      "zero — the debugger reported success but the memory was not readable"
                    : "the debuggee returned " + bytes.Length + " bytes that are not a DMI1 frame";
                return null;
            }

            // If the evaluation itself failed — process running, value isn't a DynamicMethod, bad
            // expression, timeout — a second evaluation would fail identically and cost the user
            // another ExtractTimeout for nothing. Stop here and report the original error.
            if (!evaluated)
                return null;

            // ---- fallback: the engine writes a file and returns its path ----
            //
            // We get here only when the engine RAN and produced a value but the debug engine
            // wouldn't give us the address of the returned array. Both .NET debug engines dnSpy
            // ships (CorDebug and Mono) handle SZArray in GetRawAddressValue, so this should not
            // normally trigger; the realistic trigger is CorDebug's GetArrayAddress returning null
            // because GetElementAtPosition(0) failed. It exists so such a case leaves the user with
            // a working command rather than an error.
            //
            // KNOWN LIMITATION: the path is read by THIS process. For local debugging that is the
            // same filesystem; for a Mono/Unity remote target the debuggee's %TEMP% is on another
            // machine and this will report "produced <path> but it could not be read".
            string? path = Evaluate<string>(language, frame,
                                            BuildExtractPathExpression(enginePath, valueExpression),
                                            ExtractTimeout, cancellationToken, ReadString, out _,
                                            out var pathError);
            if (string.IsNullOrEmpty(path))
            {
                error ??= pathError;
                return null;
            }

            var viaFile = DmiFrame.TryReadFromFile(path!);
            if (viaFile is null)
                error ??= "the debuggee produced " + path + " but it could not be read " +
                          "(if the target is a remote Mono/Unity process, that path is on the " +
                          "target machine, not this one)";
            else
                error = null;
            return viaFile;
        }

        static bool IsAllZero(byte[] data)
        {
            for (int i = 0; i < data.Length; i++)
            {
                if (data[i] != 0)
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Evaluate <paramref name="expression"/> and project the resulting DbgValue with
        /// <paramref name="reader"/> while the value is still open and the process still paused.
        ///
        /// <paramref name="evaluated"/> reports whether the debuggee actually ran the expression
        /// and produced a value, which is a different question from whether <paramref name="reader"/>
        /// could make anything of it. Callers need the distinction to decide whether retrying with
        /// a different expression could possibly help.
        /// </summary>
        static T? Evaluate<T>(DbgLanguage language, DbgStackFrame frame, string expression,
                              TimeSpan funcEvalTimeout, CancellationToken cancellationToken,
                              Func<DbgValue, (T? result, string? error)> reader,
                              out bool evaluated, out string? error) where T : class
        {
            error = null;
            evaluated = false;
            DbgEvaluationContext? context = null;
            try
            {
                context = language.CreateContext(frame,
                    options: EvalContextOptions,
                    funcEvalTimeout: funcEvalTimeout,
                    cancellationToken: cancellationToken);

                var evalInfo = new DbgEvaluationInfo(context, frame, cancellationToken);

                DbgEvaluationResult res = language.ExpressionEvaluator.Evaluate(
                    evalInfo, expression, DbgEvaluationOptions.Expression, state: null);

                if (res.Error is not null)
                {
                    error = res.Error;
                    return null;
                }
                DbgValue? value = res.Value;
                if (value is null)
                {
                    error = "the expression produced no value";
                    return null;
                }

                try
                {
                    // A thrown exception inside the func-eval still yields a value — the exception
                    // object. Report it rather than trying to read a PE image out of it, and leave
                    // `evaluated` false: whatever threw (a bad engine path, a LoadFile failure)
                    // would throw again for the fallback expression too.
                    if (res.IsThrownException)
                    {
                        error = "the expression threw an exception inside the debuggee";
                        return null;
                    }

                    evaluated = true;

                    var (result, readError) = reader(value);
                    error = readError;
                    return result;
                }
                finally { value.Close(); }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
            finally
            {
                if (context is not null)
                {
                    try { context.Close(); } catch { }
                }
            }
        }

        static (string? result, string? error) ReadString(DbgValue value)
        {
            // DbgValue (dnSpy.Contracts.Debugger) exposes HasRawValue / RawValue directly. There is
            // no DbgValue.GetRawValue() — that lives on DbgDotNetValue in the separate
            // dnSpy.Contracts.Debugger.DotNet assembly.
            if (!value.HasRawValue)
                return (null, "the result had no readable raw value");
            var s = value.RawValue as string;
            if (string.IsNullOrEmpty(s))
                return (null, "the result was not a string");
            return (s, null);
        }

        /// <summary>
        /// Copy a byte[] out of the debuggee.
        ///
        /// GetRawAddressValue(onlyDataAddress: true) on an SZArray returns the address of element 0
        /// and elementSize * length — for byte[] that is exactly the array contents. The address is
        /// only valid while the runtime stays paused, which it does for the duration of this call.
        /// Chunked at 8 KB, matching dnSpy's own Save implementation.
        ///
        /// Note that DbgProcess.ReadMemory returns void and cannot fail: an unreadable page is
        /// zero-filled (DbgProcessImpl.cs:311-345). The caller checks for an all-zero buffer.
        /// </summary>
        static (byte[]? result, string? error) ReadByteArray(DbgValue value)
        {
            var addr = value.GetRawAddressValue(onlyDataAddress: true);
            if (addr is null)
                return (null, "the debug engine did not expose the address of the returned array");
            if (addr.Value.Length == 0)
                return (null, "the debuggee returned an empty array");
            if (addr.Value.Length > MaxTransferBytes)
                return (null, "the debuggee returned an implausibly large array (" +
                              addr.Value.Length + " bytes)");

            var data = new byte[(int)addr.Value.Length];
            const int ChunkSize = 0x2000;
            ulong currAddr = addr.Value.Address;
            int pos = 0;
            try
            {
                while (pos < data.Length)
                {
                    int bytesToRead = Math.Min(ChunkSize, data.Length - pos);
                    value.Process.ReadMemory(currAddr, data, pos, bytesToRead);
                    currAddr += (uint)bytesToRead;
                    pos += bytesToRead;
                }
            }
            catch (Exception ex)
            {
                return (null, "reading the debuggee's memory failed: " + ex.Message);
            }

            return (data, null);
        }

        // ---- present the result (UI THREAD) -----------------------------------------------------

        void OpenAssembly(DmiFrame frame, DbgProcess process)
        {
            var tabService = documentTabService.Value;
            var treeView = tabService.DocumentTreeView;
            var documentService = treeView.DocumentService;

            var (keyId, virtualFilename) = DynamicMethodDocument.NewIdentity(frame.Name, ".dll");

            var doc = DynamicMethodDocument.TryCreate(documentService, frame.Payload,
                                                     virtualFilename, keyId, process);
            if (doc is null)
            {
                messageBoxService.Show(
                    "The DynamicMethod was rebuilt, but dnSpy could not load the resulting image " +
                    "(" + frame.Payload.Length + " bytes)." + Environment.NewLine + Environment.NewLine +
                    "This usually means the rebuilt module is malformed rather than that anything " +
                    "went wrong in transit.",
                    MsgBoxButton.OK, appWindow.MainWindow);
                return;
            }

            // The key is minted fresh per dump, so this can only match if something upstream reused
            // an identity. Check anyway rather than adding a duplicate.
            var existing = documentService.Find(doc.Key);
            IDsDocument added;
            if (existing is not null)
            {
                // v2.4: the document we just built (and its parsed ModuleDefMD) is being thrown
                // away. This is the one situation in which dnSpy disposes a document itself
                // (DsDocumentService.cs:335,405,411), so match that contract instead of dropping it
                // on the floor.
                added = existing;
                doc.Dispose();
            }
            else
            {
                // delayLoad: false is what makes the tree node exist by the time this returns.
                // See the class remarks.
                added = documentService.ForceAdd(doc, delayLoad: false, data: null);
            }

            // v2.4.1: SURFACE THE WARNINGS.
            //
            // AssemblyRebuilder.EmitWarnings exists because on a successful rebuild there is no
            // other channel: the IL text dump is only produced when the rebuild FAILS. It writes
            // them as `public const string __Warning_N` fields on DynMethodDump.Container — and
            // then this command navigated straight to the METHOD node, where dnSpy shows the method
            // and nothing else. The warnings were one click away and, in practice, missed.
            //
            // So: when there are warnings we land on the TYPE node instead, which renders the
            // warning fields and the method body together, and we also append them to the Output
            // pane as a durable, timestamped record that survives closing the tab.
            List<string> warnings = ReadWarnings(added);
            if (warnings.Count != 0)
                LogWarnings(frame.Name, warnings);

            Navigate(tabService, treeView, added, preferTypeNode: warnings.Count != 0);
        }

        /// <summary>
        /// Read back the <c>__Warning_N</c> literal fields the rebuilder emitted, in order.
        /// Keep the names in sync with AssemblyRebuilder.EmitWarnings.
        /// </summary>
        static List<string> ReadWarnings(IDsDocument doc)
        {
            var result = new List<string>();
            var module = doc.ModuleDef;
            if (module is null)
                return result;

            foreach (var type in module.Types)
            {
                if (type.IsGlobalModuleType)
                    continue;
                var numbered = new List<(int index, string text)>();
                foreach (var f in type.Fields)
                {
                    if (!f.IsLiteral)
                        continue;
                    string name = f.Name;
                    if (!name.StartsWith(WarningFieldPrefix, StringComparison.Ordinal))
                        continue;
                    if (!int.TryParse(name.Substring(WarningFieldPrefix.Length),
                                      NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
                        continue;

                    object? v = f.Constant?.Value;
                    string? text = v as string ?? (v is UTF8String u ? u.String : null);
                    if (!string.IsNullOrEmpty(text))
                        numbered.Add((idx, text!));
                }
                if (numbered.Count != 0)
                {
                    numbered.Sort((a, b) => a.index.CompareTo(b.index));
                    foreach (var w in numbered)
                        result.Add(w.text);
                    return result;
                }
            }
            return result;
        }

        /// <summary>Keep in sync with AssemblyRebuilder.EmitWarnings.</summary>
        const string WarningFieldPrefix = "__Warning_";

        /// <summary>
        /// Append the warnings to the Output pane WITHOUT stealing focus. Rearranging the user's
        /// layout on every dump would be worse than the problem; the type node already puts them
        /// on screen, and this is the copyable record.
        /// </summary>
        void LogWarnings(string name, List<string> warnings)
        {
            try
            {
                var pane = outputService.Value.Create(OutputPaneGuid, OutputPaneName, ContentTypes.IL);
                pane.WriteLine(BoxedTextColor.Text,
                    "// ===== " + name + ": rebuilt with " + warnings.Count + " warning(s) =====");
                for (int i = 0; i < warnings.Count; i++)
                    pane.WriteLine(BoxedTextColor.Text, "//   [" + i + "] " + warnings[i]);
                pane.WriteLine(BoxedTextColor.Text, "");
            }
            catch
            {
                // The Output window is a convenience here, not the delivery mechanism - the
                // warnings are in the assembly itself either way.
            }
        }

        /// <summary>
        /// Prefer landing on the rebuilt method itself; fall back to the assembly node.
        /// FindNode(MethodDef) walks module -> namespace -> type -> method, calling
        /// EnsureChildrenLoaded at each level, so it materialises whatever it needs.
        /// </summary>
        void Navigate(IDocumentTabService tabService, IDocumentTreeView treeView, IDsDocument doc,
                      bool preferTypeNode)
        {
            MethodDef? method = FindRebuiltMethod(doc);

            // v2.4.1: with warnings present, the container TYPE is the more useful landing spot -
            // dnSpy renders the __Warning_* fields and every rebuilt method in one view, so the
            // caveats are on screen next to the code they qualify.
            if (preferTypeNode && method?.DeclaringType is not null)
            {
                var typeNode = treeView.FindNode(method.DeclaringType);
                if (typeNode is not null)
                {
                    tabService.FollowReference(typeNode, newTab: false);
                    return;
                }
            }

            if (method is not null)
            {
                var methodNode = treeView.FindNode(method);
                if (methodNode is not null)
                {
                    tabService.FollowReference(methodNode, newTab: false);
                    return;
                }
            }

            var node = treeView.FindNode(doc);
            if (node is not null)
            {
                tabService.FollowReference(node, newTab: false);
                return;
            }

            messageBoxService.Show(
                "The rebuilt assembly was loaded but dnSpy did not create a tree node for it.",
                MsgBoxButton.OK, appWindow.MainWindow);
        }

        /// <summary>
        /// AssemblyRebuilder emits a type DynMethodDump.Container holding the rebuilt method — and,
        /// since v2.2, one extra static method for every nested DynamicMethod it expanded. "The
        /// first static method with a body" is therefore no longer sufficient on its own, so the
        /// rebuilder also emits a const string field naming the entry point and we prefer that.
        ///
        /// The rebuilder still adds the root first, so the positional fallback stays correct for
        /// assemblies produced by older engine builds (and if the marker ever disappears).
        /// </summary>
        static MethodDef? FindRebuiltMethod(IDsDocument doc)
        {
            var module = doc.ModuleDef;
            if (module is null)
                return null;

            foreach (var type in module.Types)
            {
                if (type.IsGlobalModuleType)
                    continue;

                string? entryName = GetEntryPointName(type);
                if (entryName is not null)
                {
                    foreach (var m in type.Methods)
                    {
                        if (m.IsStatic && m.HasBody && m.Name == entryName)
                            return m;
                    }
                }

                foreach (var m in type.Methods)
                {
                    if (m.IsStatic && m.HasBody)
                        return m;
                }
            }
            return null;
        }

        /// <summary>Keep this name in sync with AssemblyRebuilder.EntryPointFieldName.</summary>
        const string EntryPointFieldName = "__DynamicMethodInspector_ENTRYPOINT";

        static string? GetEntryPointName(TypeDef type)
        {
            foreach (var f in type.Fields)
            {
                if (!f.IsLiteral || f.Name != EntryPointFieldName)
                    continue;

                // The module was written by dnlib and re-read by ModuleDefMD, so a string constant
                // comes back as System.String; UTF8String is handled anyway in case a future dnlib
                // hands one over directly.
                object? v = f.Constant?.Value;
                if (v is string s && s.Length != 0)
                    return s;
                if (v is UTF8String u && !UTF8String.IsNullOrEmpty(u))
                    return u.String;
            }
            return null;
        }

        /// <summary>
        /// Show IL text (or an error) in the Output window instead of writing a temp file and
        /// shelling out to whatever is registered for .il — which is what v1.x did, and which both
        /// defeats the point of not touching the disk and usually opens Notepad.
        /// </summary>
        void ShowText(DmiFrame frame)
        {
            string text = new UTF8Encoding(false).GetString(frame.Payload);

            // The primary transport encodes without a BOM, but the file fallback reads back what
            // Dumper.DumpToFile wrote with Encoding.UTF8 — which does emit one. Decoding that with
            // a BOM-less UTF8Encoding leaves a stray U+FEFF at the head of the text, which shows up
            // in the Output window as an invisible first character.
            if (text.Length > 0 && text[0] == '\uFEFF')
                text = text.Substring(1);

            try
            {
                var pane = outputService.Value.Create(OutputPaneGuid, OutputPaneName, ContentTypes.IL);
                pane.Clear();
                // IOutputWriter derives from ITextColorWriter, so the colour comes FIRST here.
                // (dnSpy.Contracts.Scripting has a same-named interface with the opposite order;
                // this file uses dnSpy.Contracts.Output.)
                pane.WriteLine(BoxedTextColor.Text, "// ===== " + frame.Name + " =====");
                pane.Write(BoxedTextColor.Text, text);

                toolWindowService.Value.Show(OutputWindowGuid);
                outputService.Value.Select(OutputPaneGuid);
            }
            catch (Exception ex)
            {
                // Last resort: at least don't lose the dump.
                bool copied = false;
                try { Clipboard.SetText(text); copied = true; } catch { }
                messageBoxService.Show(
                    "Couldn't write to the Output window (" + ex.Message + ")." + Environment.NewLine +
                    (copied ? "The IL dump has been copied to your clipboard instead."
                            : "The IL dump could not be copied to the clipboard either."),
                    MsgBoxButton.OK, appWindow.MainWindow);
            }
        }

        // ---- the wire format -----------------------------------------------------------------

        const byte KindAssembly = 1;
        const byte KindIlText = 2;
        const byte KindError = 3;

        /// <summary>
        /// The frame Dumper.RebuildOrDumpBytes produces. Keep in sync with the layout documented
        /// there:
        ///
        ///     [0..3] "DMI1" | [4] kind | [5..8] nameLen LE | [9..12] payloadLen LE | name | payload
        /// </summary>
        readonly struct DmiFrame
        {
            public byte Kind { get; }
            public string Name { get; }
            public byte[] Payload { get; }

            DmiFrame(byte kind, string name, byte[] payload)
            {
                Kind = kind;
                Name = name;
                Payload = payload;
            }

            public static DmiFrame? TryParse(byte[] buf)
            {
                if (buf is null || buf.Length < 13)
                    return null;
                if (buf[0] != (byte)'D' || buf[1] != (byte)'M' || buf[2] != (byte)'I' || buf[3] != (byte)'1')
                    return null;

                byte kind = buf[4];
                int nameLen = ReadI4LE(buf, 5);
                int payloadLen = ReadI4LE(buf, 9);
                if (nameLen < 0 || payloadLen < 0)
                    return null;
                // Guard against a truncated read rather than trusting the declared lengths.
                if (13L + nameLen + payloadLen > buf.Length)
                    return null;

                var name = new UTF8Encoding(false).GetString(buf, 13, nameLen);
                var payload = new byte[payloadLen];
                Buffer.BlockCopy(buf, 13 + nameLen, payload, 0, payloadLen);
                return new DmiFrame(kind, name, payload);
            }

            /// <summary>
            /// Fallback transport only: read what the legacy path wrote, then delete it so the
            /// debuggee's %TEMP% is left as clean as the primary path leaves it.
            /// </summary>
            public static DmiFrame? TryReadFromFile(string path)
            {
                try
                {
                    if (!File.Exists(path))
                        return null;
                    var bytes = File.ReadAllBytes(path);
                    byte kind = path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                        ? KindAssembly : KindIlText;
                    var name = Path.GetFileNameWithoutExtension(path);
                    try { File.Delete(path); } catch { /* best effort */ }
                    return new DmiFrame(kind, name, bytes);
                }
                catch
                {
                    return null;
                }
            }

            static int ReadI4LE(byte[] buf, int offset) =>
                buf[offset] | (buf[offset + 1] << 8) | (buf[offset + 2] << 16) | (buf[offset + 3] << 24);
        }
    }
}
