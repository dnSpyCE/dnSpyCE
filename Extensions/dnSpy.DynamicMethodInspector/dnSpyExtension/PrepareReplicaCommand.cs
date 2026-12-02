using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

using dnSpy.Contracts.App;
using dnSpy.Contracts.Debugger;
using dnSpy.Contracts.Debugger.CallStack;
using dnSpy.Contracts.Debugger.Evaluation;
using dnSpy.Contracts.Debugger.References;
using dnSpy.Contracts.Documents;
using dnSpy.Contracts.Menus;
using dnSpy.Contracts.Output;
using dnSpy.Contracts.Text;

namespace DynamicMethodInspector.DnSpyExtension
{
    /// <summary>
    /// "A-1": prepare a DEBUGGABLE REPLICA of the selected DynamicMethod.
    ///
    /// ==================== WHY THIS COMMAND EXISTS ====================
    ///
    /// You cannot set a breakpoint inside a live DynamicMethod, and that is not a dnSpy limitation.
    /// Measured on a real target: an executing DynamicMethod is reported by ICorDebug as the
    /// internal stub frame CorDebugInternalFrameType.STUBFRAME_LIGHTWEIGHT_FUNCTION — dnSpy renders
    /// it "Lightweight Function", Visual Studio renders it the same, and VS uses the *newer*
    /// stack-walking API (ICorDebugThread3::CreateStackWalk) while dnSpy uses the legacy chain
    /// enumeration. Two independent debuggers, two different APIs, identical answer: there is no
    /// ICorDebugILFrame, so there is no function, no token, no IL offset, no locals, and nothing
    /// for a breakpoint to bind to.
    ///
    /// So this command stops trying to debug the original and makes something debuggable instead.
    ///
    /// ==================== WHAT IT DOES ====================
    ///
    ///   1. func-evals Dumper.LoadReplica(&lt;the selected value&gt;) in the debuggee. That rebuilds
    ///      the DynamicMethod into a real assembly (byte-for-byte the same IL) and loads it with
    ///      Assembly.Load(byte[]). Nothing is written to disk and the method is NOT invoked.
    ///
    ///   2. The CLR raises LoadModule, and dnSpy configures the new module the way it configures
    ///      every in-memory module (DnDebugger.cs:758-769 + DebugOptionsProviderImpl.cs:46,97):
    ///      EnableJITDebugging(trackJITInfo: true, allowJitOptimizations: false) and
    ///      CORDEBUG_JIT_DISABLE_OPTIMIZATION. That is the whole trick — the CLR will now build an
    ///      IL-to-native map for every method it JITs out of this module, and will not optimize the
    ///      locals away. A DynamicMethod belongs to no module's JIT policy and gets neither.
    ///
    ///      Note this happens DURING the func-eval and works anyway: dnSpy suppresses breakpoints
    ///      while evaluating (DnDebugger.cs:1001) but still processes LoadModule.
    ///
    ///   3. It navigates to the new module so you can set a breakpoint in the replica — which works
    ///      before the replica has ever run, because a dnSpy breakpoint is module+token+offset and
    ///      binds through GetFunctionFromToken -> ILCode -> CreateBreakpoint
    ///      (DnCodeBreakpoint.cs:93-106), none of which needs a JITted method.
    ///
    ///   4. It puts the redirect expression on the clipboard. You run that once in the Watch
    ///      window, and the program's own next call goes into the replica.
    ///
    /// ==================== WHAT IT IS NOT ====================
    ///
    /// You end up debugging a COPY. The IL is identical, so what it does is what the original does.
    /// The execution you watch is not the original call, a nested DynamicMethod resolves to the
    /// rebuilt sibling rather than the original, and any other holder of the original delegate is
    /// untouched by a redirect applied to one field. The dialog says all of this out loud, because
    /// an analyst who believes they are watching the original will draw wrong conclusions about
    /// state and timing.
    /// </summary>
    [ExportMenuItem(
        Header = "Prepare debuggable DynamicMethod replica",
        Group = MenuConstants.GROUP_CTX_DBG_VARIABLES_WINDOW_VALUES,
        Order = 1010)]
    sealed class PrepareReplicaCommand : DynamicMethodCtxMenuCommand
    {
        static readonly TimeSpan WarmupTimeout = TimeSpan.FromSeconds(30);
        static readonly TimeSpan LoadTimeout = TimeSpan.FromSeconds(60);

        // Same reasoning as OpenDynamicMethodCommand: None means suspendOtherThreads, and our
        // payload's first act is Assembly.Load, which takes the loader lock.
        const DbgEvaluationContextOptions EvalContextOptions =
            DbgEvaluationContextOptions.RunAllThreads;

        /// <summary>How long to keep looking for the new module after the load returns.</summary>
        const int ModuleSearchAttempts = 20;
        const int ModuleSearchDelayMs = 100;

        readonly Lazy<DbgCallStackService> callStackService;
        readonly Lazy<DbgLanguageService> languageService;
        readonly Lazy<ReferenceNavigatorService> referenceNavigatorService;
        readonly Lazy<IOutputService> outputService;
        readonly IAppWindow appWindow;
        readonly IMessageBoxService messageBoxService;

        static int running;

        [ImportingConstructor]
        PrepareReplicaCommand(
            Lazy<DbgCallStackService> callStackService,
            Lazy<DbgLanguageService> languageService,
            Lazy<ReferenceNavigatorService> referenceNavigatorService,
            Lazy<IOutputService> outputService,
            IAppWindow appWindow,
            IMessageBoxService messageBoxService)
        {
            this.callStackService = callStackService;
            this.languageService = languageService;
            this.referenceNavigatorService = referenceNavigatorService;
            this.outputService = outputService;
            this.appWindow = appWindow;
            this.messageBoxService = messageBoxService;
        }

        public override bool IsEnabled(DynamicMethodCtxMenuContext context) => running == 0;

        public override void Execute(DynamicMethodCtxMenuContext context)
        {
            string enginePath = GetEnginePath();
            if (!File.Exists(enginePath))
            {
                messageBoxService.Show(
                    "The in-debuggee engine was not found:" + Environment.NewLine + Environment.NewLine +
                    enginePath,
                    MsgBoxButton.OK, appWindow.MainWindow);
                return;
            }

            var frame = callStackService.Value.ActiveFrame;
            if (frame is null)
            {
                messageBoxService.Show("No active stack frame — is the process paused?",
                    MsgBoxButton.OK, appWindow.MainWindow);
                return;
            }

            string expression = context.Node.Expression;
            DbgRuntime runtime = frame.Runtime;
            DbgLanguage language = languageService.Value.GetCurrentLanguage(runtime.RuntimeKindGuid);

            if (Interlocked.CompareExchange(ref running, 1, 0) != 0)
                return;

            Dispatcher uiDispatcher = appWindow.MainWindow.Dispatcher;
            IAppStatusBar statusBar = appWindow.StatusBar;
            statusBar.Open();
            statusBar.Show("Building a debuggable replica of '" + expression + "'...");

            Task.Run(() =>
            {
                ReplicaInfo? info = null;
                DbgModule? module = null;
                string? error = null;
                try
                {
                    info = LoadReplica(language, frame, enginePath, expression, out error);
                    if (info is not null)
                        module = FindReplicaModule(runtime, info.Value.AssemblyName);
                }
                catch (Exception ex)
                {
                    error = ex.GetType().Name + ": " + ex.Message;
                }

                ReplicaInfo? capturedInfo = info;
                DbgModule? capturedModule = module;
                string? capturedError = error;

                uiDispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
                {
                    try
                    {
                        try { statusBar.Close(); } catch { }
                        Complete(capturedInfo, capturedModule, capturedError, enginePath, expression);
                    }
                    finally { Volatile.Write(ref running, 0); }
                }));
            });
        }

        // ---- debuggee side ----------------------------------------------------------------------

        ReplicaInfo? LoadReplica(DbgLanguage language, DbgStackFrame frame, string enginePath,
                                 string valueExpression, out string? error)
        {
            error = null;

            string? warm = Evaluate(language, frame, BuildWarmupExpression(enginePath),
                                    WarmupTimeout, out _);
            if (warm is not null && warm.IndexOf('!') >= 0)
            {
                error = "the in-debuggee engine could not start: " + warm.Substring(warm.IndexOf('!') + 1);
                return null;
            }

            string? result = Evaluate(language, frame, BuildLoadReplicaExpression(enginePath, valueExpression),
                                      LoadTimeout, out error);
            if (result is null)
                return null;

            return ReplicaInfo.TryParse(result, out error);
        }

        /// <summary>
        /// Expression evaluated INSIDE the debuggee. Same reflection shape as the other commands
        /// use, because the engine is loaded with Assembly.LoadFile and is therefore not in the
        /// compilation scope of the current frame's module — a short
        /// <c>DynamicMethodInspector.Replica.Load(x)</c> would not resolve.
        /// </summary>
        static string BuildLoadReplicaExpression(string enginePath, string valueExpression) =>
            "(string)(System.Reflection.Assembly.LoadFile(@\"" + enginePath + "\")" +
            ".GetType(\"DynamicMethodInspector.Dumper\")" +
            ".GetMethod(\"LoadReplica\", new System.Type[]{ typeof(object) })" +
            ".Invoke(null, new object[]{ (object)(" + valueExpression + ") }))";

        /// <summary>
        /// The VALUE expression the analyst pastes into the Value cell of the field that holds the
        /// delegate. dnSpy assigns by editing that cell (ValueNodeImpl.SaveEditableValue ->
        /// RawNode.Assign), so what is pasted is the new value, not an assignment statement.
        ///
        /// The cast to <paramref name="delegateTypeName"/> is what makes it directly pasteable:
        /// Invoke returns object, and object -> Func&lt;int,int&gt; needs an explicit cast. The
        /// engine reports that type name in C#-parseable form precisely so we can put it here.
        /// </summary>
        static string BuildRedirectExpression(string enginePath, string key,
                                              string delegateExpression, string delegateTypeName)
        {
            string cast = string.IsNullOrEmpty(delegateTypeName)
                ? "(System.Delegate)" : "(" + delegateTypeName + ")";
            return cast + "(System.Reflection.Assembly.LoadFile(@\"" + enginePath + "\")" +
                   ".GetType(\"DynamicMethodInspector.Replica\")" +
                   ".GetMethod(\"MakeDelegateLike\", new System.Type[]{ typeof(string), typeof(System.Delegate) })" +
                   ".Invoke(null, new object[]{ \"" + key + "\", (object)(" + delegateExpression + ") }))";
        }

        /// <summary>
        /// Diagnostics for when a redirect throws. The debugger reports only the exception TYPE
        /// ("TargetInvocationException"), so the analyst needs a way to ask what actually happened.
        /// </summary>
        static string BuildStatusExpression(string enginePath) =>
            "(string)(System.Reflection.Assembly.LoadFile(@\"" + enginePath + "\")" +
            ".GetType(\"DynamicMethodInspector.Replica\")" +
            ".GetMethod(\"Status\", new System.Type[0])" +
            ".Invoke(null, null))";

        /// <summary>For the case where the program stores the DynamicMethod itself.</summary>
        static string BuildTrampolineExpression(string enginePath, string key) =>
            "(System.Reflection.Emit.DynamicMethod)(System.Reflection.Assembly.LoadFile(@\"" + enginePath + "\")" +
            ".GetType(\"DynamicMethodInspector.Replica\")" +
            ".GetMethod(\"MakeTrampoline\", new System.Type[]{ typeof(string) })" +
            ".Invoke(null, new object[]{ \"" + key + "\" }))";

        string? Evaluate(DbgLanguage language, DbgStackFrame frame, string expression,
                         TimeSpan timeout, out string? error)
        {
            error = null;
            DbgEvaluationContext? context = null;
            try
            {
                context = language.CreateContext(frame, options: EvalContextOptions,
                                                 funcEvalTimeout: timeout,
                                                 cancellationToken: CancellationToken.None);
                var evalInfo = new DbgEvaluationInfo(context, frame, CancellationToken.None);
                DbgEvaluationResult res = language.ExpressionEvaluator.Evaluate(
                    evalInfo, expression, DbgEvaluationOptions.Expression, state: null);

                if (res.Error is not null) { error = res.Error; return null; }
                DbgValue? value = res.Value;
                if (value is null) { error = "the expression produced no value"; return null; }
                try
                {
                    if (res.IsThrownException)
                    {
                        error = "the expression threw an exception inside the debuggee";
                        return null;
                    }
                    if (!value.HasRawValue)
                    {
                        error = "the result had no readable raw value";
                        return null;
                    }
                    var s = value.RawValue as string;
                    if (string.IsNullOrEmpty(s))
                    {
                        error = "the result was not a string";
                        return null;
                    }
                    return s;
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
                if (context is not null) { try { context.Close(); } catch { } }
            }
        }

        /// <summary>
        /// Find the module the debuggee just loaded.
        ///
        /// Polled rather than read once: the LoadModule callback is handled on the debugger thread
        /// and reaches DbgRuntime.Modules through DbgManager's message queue, so it is not
        /// guaranteed to be visible the instant the func-eval returns. Runs on a worker thread, so
        /// the sleeping is harmless.
        /// </summary>
        static DbgModule? FindReplicaModule(DbgRuntime runtime, string assemblySimpleName)
        {
            if (string.IsNullOrEmpty(assemblySimpleName))
                return null;

            for (int attempt = 0; attempt < ModuleSearchAttempts; attempt++)
            {
                foreach (var m in runtime.Modules)
                {
                    if (!m.IsInMemory && !m.IsDynamic)
                        continue;
                    if (Matches(m.Name, assemblySimpleName) || Matches(m.Filename, assemblySimpleName))
                        return m;
                }
                Thread.Sleep(ModuleSearchDelayMs);
            }
            return null;

            static bool Matches(string? s, string name) =>
                s is not null && s.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // ---- UI thread --------------------------------------------------------------------------

        void Complete(ReplicaInfo? info, DbgModule? module, string? error,
                      string enginePath, string valueExpression)
        {
            if (info is null)
            {
                messageBoxService.Show(
                    "Couldn't build a debuggable replica." + Environment.NewLine +
                    (string.IsNullOrEmpty(error) ? "" : Environment.NewLine + "Reason: " + error + Environment.NewLine) +
                    Environment.NewLine +
                    "A replica needs the DynamicMethod's IL — but NOT a prior execution. If the " +
                    "rebuild itself failed (calli, a branch into the middle of an instruction, ...), " +
                    "use \"View DynamicMethod IL + C#\" instead; it falls back to an IL text dump.",
                    MsgBoxButton.OK, appWindow.MainWindow);
                return;
            }

            ReplicaInfo r = info.Value;

            if (module is not null)
            {
                // Navigate to the module IN THE DEBUGGEE. This matters: a breakpoint only binds if
                // it is set on the document whose ModuleId matches the running module. The
                // extension's own DynamicMethodDocument (what "View DynamicMethod IL + C#" opens)
                // is a separate dnSpy-side copy and breakpoints there bind to nothing.
                //
                // useMemory: false is correct for an in-memory module - dnSpy's own
                // "Open Module from Memory" command is disabled for those precisely because the
                // ordinary path already reads them from memory (ModulesOperations.cs:182).
                try { referenceNavigatorService.Value.GoTo(new DbgLoadModuleReference(module, useMemory: false)); }
                catch { module = null; }
            }

            bool haveDelegate = !string.IsNullOrEmpty(r.DelegateTypeName);
            string redirect = BuildRedirectExpression(enginePath, r.Key, valueExpression, r.DelegateTypeName);
            string trampoline = BuildTrampolineExpression(enginePath, r.Key);

            // Clipboard gets whichever one is ready to use without editing. Right-clicking a
            // delegate (the normal case, because that is how generated code is consumed) gives us
            // its exact type, so the redirect needs no hand-editing at all. Right-clicking a raw
            // DynamicMethod does not, so the trampoline — which needs no type — is the better
            // default there.
            string primary = haveDelegate ? redirect : trampoline;
            bool copied = false;
            try { Clipboard.SetText(primary); copied = true; } catch { }

            // ALWAYS publish the expression somewhere selectable, and always show it in the dialog.
            //
            // The first version said "<the expression on your clipboard>" whenever the copy
            // succeeded, and showed the expression only when it failed. That is exactly backwards:
            // the analyst could not see what they were about to paste, could not check it, and had
            // no way to recover once the clipboard was overwritten by the next thing they copied —
            // which, mid-debug, is soon. The predictable result is pasting something that merely
            // LOOKS like the expression, and a compiler error that says nothing useful.
            //
            // A MessageBox is also a poor container for a 400-character expression you need to
            // copy, so the Output pane gets a selectable, persistent copy as well.
            WriteExpressionsToOutput(r, redirect, trampoline, BuildStatusExpression(enginePath), haveDelegate);

            string nl = Environment.NewLine;
            var sb = new StringBuilder();
            sb.Append("A debuggable replica is loaded in the debuggee.").Append(nl).Append(nl);
            sb.Append("  assembly : ").Append(r.AssemblyName).Append(nl);
            sb.Append("  method   : ").Append(r.TypeName).Append("::").Append(r.MethodName).Append(nl);
            sb.Append("  signature: ").Append(r.ReturnType).Append(' ').Append(r.Parameters).Append(nl);
            sb.Append("  key      : ").Append(r.Key).Append(nl);
            if (haveDelegate)
                sb.Append("  delegate : ").Append(r.DelegateTypeName).Append(nl);
            if (r.WarningCount != 0)
                sb.Append("  WARNINGS : ").Append(r.WarningCount)
                  .Append(" — read them on the Container type before you trust the replica.").Append(nl);
            sb.Append(nl);

            sb.Append("STEP 1  Set a breakpoint in the replica").Append(nl);
            sb.Append(module is not null
                ? "        The replica module is open. Find " + r.MethodName + " and press F9."
                : "        Debug > Windows > Modules, double-click " + r.AssemblyName +
                  ", find " + r.MethodName + ", press F9.");
            sb.Append(nl);
            sb.Append("        It binds even though the replica has never run — a dnSpy breakpoint is").Append(nl);
            sb.Append("        module+token+offset and lands at first JIT.").Append(nl).Append(nl);

            sb.Append("STEP 2  Redirect the program's own call").Append(nl);
            if (haveDelegate)
            {
                sb.Append("        Right-click the row holding the delegate > Edit Value, then paste:").Append(nl).Append(nl);
                sb.Append(redirect).Append(nl).Append(nl);
                sb.Append("        It is complete — the cast to ").Append(r.DelegateTypeName).Append(" is already there,").Append(nl);
                sb.Append("        and the delegate's target is copied across, so closures survive.").Append(nl);
            }
            else
            {
                sb.Append("        You right-clicked a DynamicMethod, not a delegate, so its delegate type").Append(nl);
                sb.Append("        is unknown. Two options:").Append(nl).Append(nl);
                sb.Append("        (a) The field holds the DynamicMethod itself — Edit Value on it and paste").Append(nl);
                sb.Append("            this 3-instruction trampoline into the replica:").Append(nl).Append(nl);
                sb.Append(trampoline).Append(nl).Append(nl);
                sb.Append("        (b) The field holds a DELEGATE built from it — right-click THAT row and").Append(nl);
                sb.Append("            run this command again; you will get a ready-to-paste redirect.").Append(nl);
            }
            sb.Append(nl);

            sb.Append("STEP 3  Press F5 and let the program reach its own call site.").Append(nl);
            sb.Append("        Not the Watch window: dnSpy ignores every breakpoint while it is").Append(nl);
            sb.Append("        evaluating, so calling the replica from Watch gives you a return value").Append(nl);
            sb.Append("        and nothing else. Stepping, Locals and Watch all work once you are in.").Append(nl);
            sb.Append(nl);

            sb.Append("WHAT YOU ARE WATCHING").Append(nl);
            sb.Append("  A COPY. Its IL is byte-for-byte the original's, so what it does is what the").Append(nl);
            sb.Append("  original does — but this is not the original call. A nested DynamicMethod").Append(nl);
            sb.Append("  resolves to the rebuilt sibling, and any OTHER holder of the original delegate").Append(nl);
            sb.Append("  is unaffected by the one field you reassign.").Append(nl).Append(nl);
            sb.Append("  The original ran with skipVisibility. The replica carries").Append(nl);
            sb.Append("  IgnoresAccessChecksTo, which .NET Core honours and .NET Framework does not —").Append(nl);
            sb.Append("  there, a replica touching private members throws MethodAccessException.").Append(nl);

            sb.Append(nl);
            sb.Append(copied
                ? "The expression above is on your clipboard, and also in the \"" + OutputPaneName +
                  "\" pane of the Output window (Debug > Windows > Output) if you need it again."
                : "The clipboard could not be written. The expression is also in the \"" + OutputPaneName +
                  "\" pane of the Output window (Debug > Windows > Output), where you can select it.");
            sb.Append(nl).Append("Paste it EXACTLY — one line, no line breaks, and do NOT retype the path.").Append(nl);
            sb.Append("Assembly.LoadFile caches by PATH: a different spelling of the same file is a").Append(nl);
            sb.Append("different Assembly with its own empty registry, and the redirect will throw").Append(nl);
            sb.Append("TargetInvocationException.").Append(nl).Append(nl);
            sb.Append("If it does throw, put THIS in a Watch row to see what the engine thinks:").Append(nl).Append(nl);
            sb.Append(BuildStatusExpression(enginePath)).Append(nl);

            messageBoxService.Show(sb.ToString(), MsgBoxButton.OK, appWindow.MainWindow);
        }

        /// <summary>
        /// Put both expressions in the Output pane as selectable text. Deliberately does NOT steal
        /// focus: rearranging the layout on every invocation would be worse than the problem, and
        /// the dialog already tells the analyst where to look.
        /// </summary>
        void WriteExpressionsToOutput(ReplicaInfo r, string redirect, string trampoline,
                                      string statusExpression, bool haveDelegate)
        {
            try
            {
                var pane = outputService.Value.Create(OutputPaneGuid, OutputPaneName, ContentTypes.IL);
                pane.WriteLine(BoxedTextColor.Text,
                    "// ===== replica " + r.Key + "  ->  " + r.TypeName + "::" + r.MethodName + " =====");
                if (haveDelegate)
                {
                    pane.WriteLine(BoxedTextColor.Text,
                        "// Edit Value on the field holding the delegate, and paste this ONE LINE:");
                    pane.WriteLine(BoxedTextColor.Text, redirect);
                    pane.WriteLine(BoxedTextColor.Text, "//");
                    pane.WriteLine(BoxedTextColor.Text,
                        "// If the field holds the DynamicMethod itself rather than a delegate, paste this instead:");
                }
                else
                {
                    pane.WriteLine(BoxedTextColor.Text,
                        "// Edit Value on the field holding the DynamicMethod, and paste this ONE LINE:");
                }
                pane.WriteLine(BoxedTextColor.Text, trampoline);
                pane.WriteLine(BoxedTextColor.Text, "//");
                pane.WriteLine(BoxedTextColor.Text,
                    "// If a redirect throws TargetInvocationException, evaluate this in a Watch row:");
                pane.WriteLine(BoxedTextColor.Text, statusExpression);
                pane.WriteLine(BoxedTextColor.Text, "");
            }
            catch
            {
                // The dialog still carries the expression; this is the convenient copy, not the
                // delivery mechanism.
            }
        }

        // ---- the LoadReplica result string ------------------------------------------------------

        /// <summary>
        /// Parsed form of what <c>Replica.Load</c> returns. Keep in sync with that method:
        ///
        ///     DMIR1|OK|key|assembly|type|method|returnType|params|warnings
        ///     DMIR1|ERR|message
        /// </summary>
        readonly struct ReplicaInfo
        {
            public string Key { get; }
            public string AssemblyName { get; }
            public string TypeName { get; }
            public string MethodName { get; }
            public string ReturnType { get; }
            public string Parameters { get; }
            public int WarningCount { get; }
            /// <summary>Empty when the analyst right-clicked a DynamicMethod rather than a delegate.</summary>
            public string DelegateTypeName { get; }

            ReplicaInfo(string key, string assemblyName, string typeName, string methodName,
                        string returnType, string parameters, int warningCount, string delegateTypeName)
            {
                DelegateTypeName = delegateTypeName;
                Key = key;
                AssemblyName = assemblyName;
                TypeName = typeName;
                MethodName = methodName;
                ReturnType = returnType;
                Parameters = parameters;
                WarningCount = warningCount;
            }

            public static ReplicaInfo? TryParse(string s, out string? error)
            {
                error = null;
                string[] parts = s.Split('|');
                if (parts.Length < 2 || parts[0] != "DMIR1")
                {
                    error = "the debuggee returned something that is not a replica result: " +
                            (s.Length > 200 ? s.Substring(0, 200) : s);
                    return null;
                }
                if (parts[1] == "ERR")
                {
                    error = parts.Length > 2 ? Unesc(parts[2]) : "unknown error";
                    return null;
                }
                if (parts[1] != "OK" || parts.Length < 9)
                {
                    error = "malformed replica result";
                    return null;
                }
                int.TryParse(parts[8], out int warnings);
                string delegateType = parts.Length > 9 ? Unesc(parts[9]) : string.Empty;
                return new ReplicaInfo(Unesc(parts[2]), Unesc(parts[3]), Unesc(parts[4]),
                                       Unesc(parts[5]), Unesc(parts[6]), Unesc(parts[7]), warnings,
                                       delegateType);
            }

            static string Unesc(string s)
            {
                var sb = new StringBuilder(s.Length);
                for (int i = 0; i < s.Length; i++)
                {
                    if (s[i] != '\\' || i + 1 >= s.Length) { sb.Append(s[i]); continue; }
                    i++;
                    switch (s[i])
                    {
                        case 'p': sb.Append('|'); break;
                        case 'n': sb.Append('\n'); break;
                        case '\\': sb.Append('\\'); break;
                        default: sb.Append(s[i]); break;
                    }
                }
                return sb.ToString();
            }
        }
    }
}
