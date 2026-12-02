/*
    Copyright (C) 2014-2019 de4dot@gmail.com

    This file is part of dnSpy

    dnSpy is free software: you can redistribute it and/or modify
    it under the terms of the GNU General Public License as published by
    the Free Software Foundation, either version 3 of the License, or
    (at your option) any later version.

    dnSpy is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with dnSpy.  If not, see <http://www.gnu.org/licenses/>.
*/

using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Threading;
using dnlib.DotNet;
using dnlib.DotNet.Writer;
using dnSpy.AsmEditor.Properties;
using dnSpy.AsmEditor.UndoRedo;
using dnSpy.Contracts.App;
using dnSpy.Contracts.Bundles;
using dnSpy.Contracts.Documents;
using dnSpy.Contracts.Documents.Tabs;
using dnSpy.Contracts.Documents.TreeView;
using dnSpy.Contracts.Hex;

namespace dnSpy.AsmEditor.SaveModule {
	interface IDocumentSaver {
		bool AskUserToSaveIfModified(IEnumerable<object> docs);

		/// <summary>
		/// Saves all asms/hex docs and returns true if all of them were saved to disk
		/// </summary>
		/// <param name="docs">All docs to save</param>
		/// <returns></returns>
		bool Save(IEnumerable<object> docs);
	}

	[Export(typeof(IDocumentSaver))]
	sealed class DocumentSaver : IDocumentSaver {
		readonly Lazy<IUndoCommandService> undoCommandService;
		readonly Lazy<IMmapDisabler> mmapDisabler;
		readonly IAppWindow appWindow;
		readonly IDocumentTabService documentTabService;

		[ImportingConstructor]
		DocumentSaver(Lazy<IUndoCommandService> undoCommandService, Lazy<IMmapDisabler> mmapDisabler, IDocumentTabService documentTabService, IAppWindow appWindow) {
			this.undoCommandService = undoCommandService;
			this.mmapDisabler = mmapDisabler;
			this.documentTabService = documentTabService;
			this.appWindow = appWindow;
		}

		IEnumerable<object> Distinct(IEnumerable<object> objs) => undoCommandService.Value.GetUniqueDocuments(objs);

		public bool AskUserToSaveIfModified(IEnumerable<object> docs) {
			var modifiedDocs = Distinct(docs).Where(a => undoCommandService.Value.IsModified(undoCommandService.Value.GetUndoObject(a)!)).ToArray();
			if (modifiedDocs.Length == 0)
				return true;

			var msg = modifiedDocs.Length == 1 ? dnSpy_AsmEditor_Resources.AskSaveFile : dnSpy_AsmEditor_Resources.AskSaveFiles;
			var res = MsgBox.Instance.Show(msg, MsgBoxButton.Yes | MsgBoxButton.No);
			if (res == MsgBoxButton.None)
				return false;
			if (res == MsgBoxButton.No)
				return true;
			return Save(modifiedDocs);
		}

		public bool Save(IEnumerable<object> docs) {
			var objsAry = Distinct(docs).ToArray();
			if (objsAry.Length == 0)
				return true;

			var bundleDocs = new List<IDsDocument>();
			var otherObjs = new List<object>();
			foreach (var obj in objsAry) {
				if (obj is IDsDocument document && TryGetBundleInfo(document, out _, out _))
					bundleDocs.Add(document);
				else
					otherObjs.Add(obj);
			}

			bool allSaved = true;
			if (bundleDocs.Count > 0)
				allSaved &= SaveBundleDocuments(bundleDocs.ToArray());
			if (otherObjs.Count > 0)
				allSaved &= SaveDocuments(otherObjs.ToArray());
			return allSaved;
		}

		bool SaveDocuments(object[] objsAry) {
			if (objsAry.Length == 1) {
				SaveOptionsVM options;

				if (objsAry[0] is IDsDocument document) {
					var optsData = new SaveModuleOptionsVM(document);
					var optsWin = new SaveModuleOptionsDlg();
					optsWin.Owner = appWindow.MainWindow;
					optsWin.DataContext = optsData;
					var res = optsWin.ShowDialog();
					if (res != true)
						return false;
					options = optsData;
				}
				else {
					var buffer = objsAry[0] as HexBuffer;
					Debug2.Assert(buffer is not null);
					var optsData = new SaveHexOptionsVM(buffer);
					var optsWin = new SaveHexOptionsDlg();
					optsWin.Owner = appWindow.MainWindow;
					optsWin.DataContext = optsData;
					var res = optsWin.ShowDialog();
					if (res != true)
						return false;
					options = optsData;
				}

				var data = new SaveMultiModuleVM(mmapDisabler.Value, Dispatcher.CurrentDispatcher, options);
				var win = new SaveSingleModuleDlg();
				win.Owner = appWindow.MainWindow;
				win.DataContext = data;
				data.Save();
				win.ShowDialog();
				return MarkAsSaved(data, objsAry);
			}
			else {
				var data = new SaveMultiModuleVM(mmapDisabler.Value, Dispatcher.CurrentDispatcher, objsAry);
				var win = new SaveMultiModuleDlg();
				win.Owner = appWindow.MainWindow;
				win.DataContext = data;
				win.ShowDialog();
				return MarkAsSaved(data, objsAry);
			}
		}

		/// <summary>
		/// Returns true if <paramref name="document"/> is an entry inside a single file bundle.
		/// </summary>
		bool TryGetBundleInfo(IDsDocument document, out IDsDocument? bundleDocument, out BundleEntry? bundleEntry) {
			bundleDocument = null;
			bundleEntry = null;

			var documentEntry = document.BundleEntry;
			var moduleDef = document.ModuleDef;
			var location = moduleDef?.Location;

			foreach (var root in documentTabService.DocumentTreeView.DocumentService.GetDocuments()) {
				if (root is not DsBundleDocument bundle || bundle.SingleFileBundle is null)
					continue;

				// The document itself knows which bundle entry it came from.
				if (documentEntry is not null) {
					foreach (var entry in bundle.SingleFileBundle.Entries) {
						if (ReferenceEquals(entry, documentEntry)) {
							bundleDocument = bundle;
							bundleEntry = entry;
							return true;
						}
					}
				}

				// The bundle children may not have been loaded (or the saved document is another
				// instance of the same module), so also match by the module location which
				// DsBundleDocument.CreateChildren() sets to <bundle dir>\<entry path>.
				var bundleDir = Path.GetDirectoryName(bundle.Filename);
				if (moduleDef is not null && !string.IsNullOrEmpty(location) && !string.IsNullOrEmpty(bundleDir)) {
					foreach (var entry in bundle.SingleFileBundle.Entries) {
						if (string.Equals(location, Path.Combine(bundleDir, entry.RelativePath), StringComparison.OrdinalIgnoreCase)) {
							bundleDocument = bundle;
							bundleEntry = entry;
							return true;
						}
					}
				}

				if (!bundle.ChildrenLoaded)
					continue;
				foreach (var child in bundle.Children) {
					if (child.BundleEntry is null)
						continue;
					if (ReferenceEquals(child, document) ||
						(child.ModuleDef is not null && moduleDef is not null && ReferenceEquals(child.ModuleDef, moduleDef))) {
						bundleDocument = bundle;
						bundleEntry = child.BundleEntry;
						return true;
					}
				}
			}

			return false;
		}

		bool SaveBundleDocuments(IDsDocument[] documents) {
			try {
				var groups = new Dictionary<IDsDocument, Dictionary<BundleEntry, byte[]>>();
				var savedDocuments = new List<IDsDocument>();
				foreach (var document in documents) {
					if (!TryGetBundleInfo(document, out var bundleDocument, out var bundleEntry))
						continue;
					if (!groups.TryGetValue(bundleDocument!, out var entries))
						groups[bundleDocument!] = entries = new Dictionary<BundleEntry, byte[]>();
					if (!entries.ContainsKey(bundleEntry!))
						entries.Add(bundleEntry!, WriteModuleToArray(document));
					savedDocuments.Add(document);
				}

				// Rebuild each bundle only once
				foreach (var kvp in groups) {
					mmapDisabler.Value.Disable(new[] { kvp.Key.Filename });
					SingleFileBundleWriter.Write(kvp.Key.Filename, kvp.Value);
				}

				foreach (var document in savedDocuments) {
					undoCommandService.Value.MarkAsSaved(undoCommandService.Value.GetUndoObject(document)!);
					if (document.ModuleDef is not null) {
						var modNode = documentTabService.DocumentTreeView.FindNode(document.ModuleDef) as ModuleDocumentNode;
						if (modNode is not null) {
							modNode.TreeNode.RefreshUI();
							documentTabService.RefreshModifiedDocument(modNode.Document);
						}
					}
				}
				return true;
			}
			catch (Exception ex) {
				MsgBox.Instance.Show(string.Format(dnSpy_AsmEditor_Resources.SaveModules_Log_Exception, ex));
				return false;
			}
		}

		static byte[] WriteModuleToArray(IDsDocument document) {
			var optionsVM = new SaveModuleOptionsVM(document);
			var options = optionsVM.CreateWriterOptions();
			options.WritePdb = false;
			// Make sure the order of the interfaces don't change, see https://github.com/dotnet/roslyn/issues/3905
			options.MetadataOptions.Flags |= MetadataFlags.RoslynSortInterfaceImpl;

			using (var stream = new MemoryStream()) {
				if (options is NativeModuleWriterOptions nativeOptions)
					((ModuleDefMD)optionsVM.Module).NativeWrite(stream, nativeOptions);
				else
					optionsVM.Module.Write(stream, (ModuleWriterOptions)options);
				return stream.ToArray();
			}
		}

		bool MarkAsSaved(SaveMultiModuleVM vm, object[] docs) {
			bool allSaved = true;
			foreach (var doc in docs) {
				if (!vm.WasSaved(doc))
					allSaved = false;
				else {
					undoCommandService.Value.MarkAsSaved(undoCommandService.Value.GetUndoObject(doc)!);
					if (doc is IDsDocument document && string.IsNullOrEmpty(document.Filename)) {
						var filename = vm.GetSavedFileName(doc);
						if (!string2.IsNullOrWhiteSpace(filename) && document.ModuleDef is not null) {
							document.ModuleDef.Location = filename;
							document.Filename = filename;
							var modNode = documentTabService.DocumentTreeView.FindNode(document.ModuleDef) as ModuleDocumentNode;
							Debug2.Assert(modNode is not null);
							if (modNode is not null) {
								modNode.TreeNode.RefreshUI();
								documentTabService.RefreshModifiedDocument(modNode.Document);
							}
						}
					}
				}
			}
			return allSaved;
		}
	}
}
