using System;
using System.IO;
using dnSpy.Contracts.Debugger.Evaluation;
using dnSpy.Contracts.Menus;

namespace DynamicMethodInspector.DnSpyExtension
{
    /// <summary>The selected value node(s) in a Locals / Autos / Watch / Static Fields window.</summary>
    sealed class DynamicMethodCtxMenuContext
    {
        public DbgValueNode[] Nodes { get; }
        public DbgValueNode Node => Nodes[0];
        public DynamicMethodCtxMenuContext(DbgValueNode[] nodes) => Nodes = nodes;
    }

    /// <summary>
    /// Base class for our variables-window context-menu commands.
    ///
    /// WHY MenuItemBase&lt;TContext&gt; AND NOT MenuItemBase:
    /// An [ExportMenuItem] with no OwnerGuid is registered under MenuConstants.CTX_MENU_GUID, which
    /// EVERY context menu in dnSpy shares — Group and Order only control sorting within a menu, they
    /// do not scope the item to one. Since MenuItemBase.IsVisible returns true by default, v1.1's
    /// command appeared in the assembly tree, the code editor, the search window, the memory window,
    /// Breakpoints, Watch... every right-click menu in the application.
    ///
    /// dnSpy's own variables-window commands solve this with MenuItemBase&lt;TContext&gt;: the
    /// generic base calls CreateContext first and treats a null result as "not visible", so the
    /// item only materialises where the context can actually be built. We follow that pattern and
    /// additionally check the creator object's GUID, so the item is scoped to exactly the four
    /// value windows.
    /// </summary>
    abstract class DynamicMethodCtxMenuCommand : MenuItemBase<DynamicMethodCtxMenuContext>
    {
        protected sealed override object CachedContextKey => ContextKey;
        static readonly object ContextKey = new object();

        // ---- the Output window pane shared by every command in this extension -------------------
        // Shared here rather than duplicated per command: these are the kind of magic strings that
        // silently drift apart and then quietly write to two different panes.

        /// <summary>Our own pane in the Output window.</summary>
        protected static readonly Guid OutputPaneGuid = new Guid("6C7A1E4B-3F2D-4A55-9E10-8C4B2D77A901");
        protected const string OutputPaneName = "DynamicMethod IL";

        /// <summary>
        /// dnSpy/dnSpy/Output/OutputToolWindowContent.cs : OutputToolWindowContent.THE_GUID.
        /// Hard-coded because that type is internal to dnSpy.
        /// </summary>
        protected static readonly Guid OutputWindowGuid = new Guid("90A45E97-727E-4F31-8692-06E19218D99A");

        static readonly Guid VariablesWindowTreeViewGuid =
            new Guid(MenuConstants.GUIDOBJ_VARIABLES_WINDOW_TREEVIEW_GUID);

        protected sealed override DynamicMethodCtxMenuContext? CreateContext(IMenuItemContext context)
        {
            // Scope: only the Locals / Autos / Watch / Static Fields tree views.
            if (context.CreatorObject.Guid != VariablesWindowTreeViewGuid)
                return null;

            // ValueNodesVM publishes the selected nodes under GUIDOBJ_DBGVALUENODES_ARRAY_GUID.
            var nodes = context.Find<DbgValueNode[]>();
            if (nodes is null || nodes.Length == 0)
                return null;

            // We need a re-evaluatable expression to name the value inside the debuggee.
            var node = nodes[0];
            if (node is null || string.IsNullOrEmpty(node.Expression))
                return null;

            return new DynamicMethodCtxMenuContext(nodes);
        }

        /// <summary>
        /// Absolute path of the in-debuggee engine.
        ///
        /// The .x.dll is deployed to the dnSpy app root (same convention as dnSpy.Debugger.x.dll),
        /// while DynamicMethodDumper.dll and its dnlib.dll live in
        /// <c>Extensions\DynamicMethodInspector\</c> so our netstandard2.0 dnlib never shadows the
        /// app-root dnlib.dll that dnSpy itself loads. We probe that subfolder first, then fall
        /// back to the extension's own directory so a manual install that drops everything into
        /// one folder also works.
        /// </summary>
        protected static string GetEnginePath()
        {
            string baseDir;
            try { baseDir = Path.GetDirectoryName(typeof(DynamicMethodCtxMenuCommand).Assembly.Location) ?? "."; }
            catch { baseDir = "."; }

            foreach (string candidate in new[]
            {
                Path.Combine(baseDir, "Extensions", "DynamicMethodInspector", EngineFileName),
                Path.Combine(baseDir, EngineFileName),
            })
            {
                if (File.Exists(candidate))
                    return candidate;
            }

            // Nothing found: return the canonical location so the error message names the place
            // the file is supposed to be.
            return Path.Combine(baseDir, "Extensions", "DynamicMethodInspector", EngineFileName);
        }

        const string EngineFileName = "DynamicMethodDumper.dll";

        /// <summary>
        /// Expression evaluated INSIDE the debuggee: load the engine and call
        /// Dumper.RebuildOrDumpBytes(&lt;the selected value&gt;), which returns a tagged byte[]
        /// frame ("DMI1" + kind + name + payload) holding either a rebuilt PE image or the IL text
        /// fallback. Nothing is written to disk in the debuggee; the extension reads the array out
        /// of the debuggee's heap.
        ///
        /// THE (byte[]) CAST IS DEFENSIVE, NOT REQUIRED — and the distinction matters, because an
        /// earlier revision of this comment asserted the opposite and would have sent anyone
        /// debugging a transfer problem down the wrong path.
        ///
        /// MethodInfo.Invoke is typed to return object, so it is natural to assume
        /// GetRawAddressValue needs the cast to see an array. It does not: both engines derive the
        /// value's DmdType from the RUNTIME value, never from the declared slot type.
        ///   * CorDebug — DbgEngineImpl.CreateDotNetValue_CorDebug does
        ///     ReflectionTypeCreator.Create(value.ExactType), i.e. ICorDebugValue2::GetExactType.
        ///   * Mono — MonoValueTypeCreator.CreateTypeCore hits `case ObjectMirror om` (ArrayMirror
        ///     derives from ObjectMirror) and returns GetReflectionType(..., om.Type, slotType),
        ///     and GetReflectionType ALWAYS returns Create(monoType); slotType is only used to
        ///     prime a cache for debugger agents older than 2.15.
        /// So an object-typed result holding a byte[] already reports Type == byte[] and takes the
        /// SZArray path either way.
        ///
        /// We keep the cast anyway: it is a castclass on a reference type, so it costs nothing and
        /// yields the same object reference, it documents the contract with the engine, and it
        /// removes any dependence on that derivation staying runtime-based in future dnSpy or
        /// third-party debug engines. Mono's array path in particular does
        /// `Type.GetElementType()!` with a null-forgiving operator, which would be an NRE rather
        /// than a clean failure if Type ever were the declared type.
        /// </summary>
        protected static string BuildExtractExpression(string enginePath, string valueExpression)
        {
            return
                "(byte[])(System.Reflection.Assembly.LoadFile(@\"" + enginePath + "\")" +
                ".GetType(\"DynamicMethodInspector.Dumper\")" +
                ".GetMethod(\"RebuildOrDumpBytes\", new System.Type[]{ typeof(object) })" +
                ".Invoke(null, new object[]{ (object)(" + valueExpression + ") }))";
        }

        /// <summary>
        /// The pre-v2.0 expression: same work, but the engine writes a file in the debuggee and
        /// returns its path. Only used as a fallback when the debug engine can't give us the
        /// address of the returned array (see OpenDynamicMethodCommand). Even then the extension
        /// reads the file into memory, deletes it, and loads the bytes — the document is still an
        /// in-memory one, the file is just the transport.
        /// </summary>
        protected static string BuildExtractPathExpression(string enginePath, string valueExpression)
        {
            return
                "System.Reflection.Assembly.LoadFile(@\"" + enginePath + "\")" +
                ".GetType(\"DynamicMethodInspector.Dumper\")" +
                ".GetMethod(\"RebuildOrDump\", new System.Type[]{ typeof(object) })" +
                ".Invoke(null, new object[]{ (object)(" + valueExpression + ") })";
        }

        /// <summary>
        /// Cheap first evaluation that only loads and JITs the engine + dnlib. Splitting this out
        /// keeps each individual func-eval well inside its timeout.
        /// </summary>
        protected static string BuildWarmupExpression(string enginePath)
        {
            return
                "System.Reflection.Assembly.LoadFile(@\"" + enginePath + "\")" +
                ".GetType(\"DynamicMethodInspector.Dumper\")" +
                ".GetMethod(\"Warmup\", new System.Type[0])" +
                ".Invoke(null, null)";
        }
    }
}
