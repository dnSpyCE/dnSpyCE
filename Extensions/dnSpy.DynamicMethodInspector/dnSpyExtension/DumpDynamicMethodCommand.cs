using System;
using System.ComponentModel.Composition;
using System.IO;
using System.Windows;

using dnSpy.Contracts.App;
using dnSpy.Contracts.Menus;

namespace DynamicMethodInspector.DnSpyExtension
{
    /// <summary>
    /// Manual fallback: copy the extraction expression for the selected value to the clipboard so
    /// the user can run it themselves. Useful when automatic evaluation is refused (for example a
    /// runtime whose expression evaluator won't func-eval in the current context).
    ///
    /// TWO THINGS WERE WRONG WITH THE v1.1 VERSION OF THIS COMMAND:
    ///
    /// 1. It told the user to "Open Debug > Windows > Immediate". dnSpy has no Immediate window.
    ///    The Debug > Windows menu registers Breakpoints, Module Breakpoints, Exception Settings,
    ///    Output, Watch, Autos, Locals, Static Fields, Call Stack, Threads, Modules, Processes,
    ///    Memory and Disassembly — and nothing else. Anyone following that instruction got stuck
    ///    immediately. The correct host for an arbitrary expression that triggers a func-eval is
    ///    the WATCH window.
    ///
    /// 2. It was exported with no OwnerGuid and no IsVisible override, so it appeared in every
    ///    context menu in dnSpy. See DynamicMethodCtxMenuCommand for how that is now scoped.
    /// </summary>
    [ExportMenuItem(
        Header = "Copy DynamicMethod extractor expression",
        Group = MenuConstants.GROUP_CTX_DBG_VARIABLES_WINDOW_VALUES,
        Order = 1010)]
    sealed class DumpDynamicMethodCommand : DynamicMethodCtxMenuCommand
    {
        readonly IAppWindow appWindow;
        readonly IMessageBoxService messageBoxService;

        [ImportingConstructor]
        DumpDynamicMethodCommand(IAppWindow appWindow, IMessageBoxService messageBoxService)
        {
            this.appWindow = appWindow;
            this.messageBoxService = messageBoxService;
        }

        public override void Execute(DynamicMethodCtxMenuContext context)
        {
            string enginePath = GetEnginePath();

            // Deliberately the PATH expression, not the byte[] one the automatic command uses.
            // A human pasting this into the Watch window wants something they can act on, and a
            // Watch row showing "byte[10496]" is not that. The byte[] transport exists so the
            // extension can skip the disk; when the user is driving it by hand there is no
            // extension in the loop to read the debuggee's memory, so a file is the right answer.
            string expression = BuildExtractPathExpression(enginePath, context.Node.Expression);

            bool copied = false;
            try { Clipboard.SetText(expression); copied = true; } catch { /* clipboard may be busy */ }

            string engineState = File.Exists(enginePath)
                ? "found next to the extension."
                : "NOT FOUND - build DynamicMethodDumper.csproj and place DynamicMethodDumper.dll " +
                  "AND dnlib.dll beside this extension's .x.dll.";

            messageBoxService.Show(
                "Extract a DynamicMethod as IL + decompiled C#" + Environment.NewLine +
                "=============================================" + Environment.NewLine + Environment.NewLine +
                "1. Keep the process paused at a breakpoint." + Environment.NewLine + Environment.NewLine +
                "2. Open  Debug > Windows > Watch." + Environment.NewLine + Environment.NewLine +
                "3. Paste the expression below (" + (copied ? "already copied" : "shown at the end") +
                ") into a new Watch row and press Enter." + Environment.NewLine + Environment.NewLine +
                "The value of that row is a file path:" + Environment.NewLine +
                "   - ends in .dll  ->  File > Open it in dnSpy for the IL and the decompiled C#." + Environment.NewLine +
                "   - ends in .il   ->  open as text (fallback for calli / vararg / nested DynamicMethod;" + Environment.NewLine +
                "                       the file header states which one applied)." + Environment.NewLine + Environment.NewLine +
                "Note this manual route writes a file to the debuggee's %TEMP%. The one-click" + Environment.NewLine +
                "\"View DynamicMethod IL + C#\" command above does not - it carries the rebuilt" + Environment.NewLine +
                "image back through the debugger's memory-read channel and never creates a file." + Environment.NewLine + Environment.NewLine +
                "Note: the first evaluation loads the engine and dnlib into the debuggee and can take" + Environment.NewLine +
                "a few seconds. If the Watch row shows a timeout, evaluate it a second time." + Environment.NewLine + Environment.NewLine +
                "Engine DLL: " + enginePath + Environment.NewLine +
                "(" + engineState + ")" + Environment.NewLine + Environment.NewLine +
                "-------- expression --------" + Environment.NewLine + expression,
                MsgBoxButton.OK, appWindow.MainWindow);
        }
    }
}
