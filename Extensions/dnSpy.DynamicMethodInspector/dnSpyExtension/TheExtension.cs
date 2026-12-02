using System.Collections.Generic;
using dnSpy.Contracts.Extension;

namespace DynamicMethodInspector.DnSpyExtension
{
    /// <summary>
    /// dnSpy extension entry point, registered via MEF ([ExportExtension]).
    ///
    /// Verified against dnSpyEx v6.6.0: IExtension declares exactly ExtensionInfo, OnEvent and
    /// MergedResourceDictionaries, and ExtensionInfo is a sealed class with a ShortDescription
    /// property. The built assembly must be named "*.x.dll"; App.xaml.cs scans the app directory,
    /// the Extensions directory, and exactly one level of subdirectory beneath it, so
    /// <c>bin/Extensions/DynamicMethodInspector/</c> is a valid home for this DLL alongside the
    /// in-debuggee engine (DynamicMethodDumper.dll) and its dnlib.dll.
    /// </summary>
    [ExportExtension]
    public sealed class TheExtension : IExtension
    {
        public IEnumerable<string> MergedResourceDictionaries
        {
            get { yield break; }
        }

        public ExtensionInfo ExtensionInfo => new ExtensionInfo
        {
            ShortDescription = "Inspect / decompile DynamicMethod IL at runtime",
        };

        // dnSpy declares this as OnEvent(ExtensionEvent, object?); the nullable annotation only
        // matters when the project enables nullable reference types.
        public void OnEvent(ExtensionEvent @event, object? obj)
        {
            // No startup work needed; the context-menu commands drive everything.
        }
    }
}
