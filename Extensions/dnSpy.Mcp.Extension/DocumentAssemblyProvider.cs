/*
    Copyright (C) 2026 Anym0r2

    This file is part of dnSpyCE

    dnSpyCE is free software: you can redistribute it and/or modify
    it under the terms of the GNU General Public License as published by
    the Free Software Foundation, either version 3 of the License, or
    (at your option) any later version.

    dnSpyCE is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with dnSpy.  If not, see <http://www.gnu.org/licenses/>.
*/

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using dnlib.DotNet;
using dnSpy.Contracts.Documents;
using dnSpy.Contracts.Documents.Tabs;
using dnSpy.Contracts.Documents.TreeView;
using dnSpy.Mcp;

namespace dnSpy.Mcp.Extension {
	/// <summary>
	/// Exposes the assemblies dnSpy currently has open (the document tree) to the MCP tools, so an
	/// MCP client sees the same session as the GUI. Assemblies not opened in the GUI are loaded with
	/// dnlib into a fallback <see cref="AssemblySession"/>.
	/// </summary>
	sealed class DocumentAssemblyProvider : IAssemblyProvider, IDisposable {
		readonly IDsDocumentService documentService;
		readonly IDocumentTabService documentTabService;
		readonly AssemblySession fallback = new AssemblySession();

		public DocumentAssemblyProvider(IDsDocumentService documentService, IDocumentTabService documentTabService) {
			this.documentService = documentService ?? throw new ArgumentNullException(nameof(documentService));
			this.documentTabService = documentTabService ?? throw new ArgumentNullException(nameof(documentTabService));
		}

		public IReadOnlyList<LoadedAssembly> Loaded {
			get {
				var list = new List<LoadedAssembly>();
				foreach (var doc in GetDocuments()) {
					if (doc.ModuleDef is not ModuleDefMD module)
						continue;
					list.Add(ToLoadedAssembly(module, doc.Filename));
				}
				foreach (var a in fallback.Loaded) {
					if (list.Any(x => string.Equals(x.Path, a.Path, StringComparison.OrdinalIgnoreCase)))
						continue;
					list.Add(a);
				}
				return list;
			}
		}

		public LoadedAssembly Get(string? assembly) {
			var documents = GetDocuments();
			if (string.IsNullOrEmpty(assembly)) {
				var selected = TryGetSelectedAssembly();
				if (selected is not null)
					return selected;
				foreach (var doc in documents) {
					if (doc.ModuleDef is ModuleDefMD module)
						return ToLoadedAssembly(module, doc.Filename);
				}
				return fallback.Get(null);
			}

			foreach (var doc in documents) {
				if (doc.ModuleDef is not ModuleDefMD module)
					continue;
				if (!Matches(module, doc.Filename, assembly!))
					continue;
				return ToLoadedAssembly(module, doc.Filename);
			}
			return fallback.Get(assembly);
		}

		public LoadedAssembly Open(string path) {
			var fullPath = Path.GetFullPath(path);
			foreach (var doc in GetDocuments()) {
				if (doc.ModuleDef is not ModuleDefMD module)
					continue;
				if (string.Equals(doc.Filename, fullPath, StringComparison.OrdinalIgnoreCase))
					return ToLoadedAssembly(module, doc.Filename);
			}
			return fallback.Open(fullPath);
		}

		public string Decompile(object member, string? language) => fallback.Decompile(member, language);

		public IReadOnlyList<LoadedAssembly> LoadReferences(LoadedAssembly assembly) {
			var result = new List<LoadedAssembly>();
			foreach (var loadedReference in fallback.LoadReferences(assembly)) {
				var document = FindDocument(loadedReference);
				result.Add(document is not null && document.ModuleDef is ModuleDefMD module
					? ToLoadedAssembly(module, document.Filename)
					: loadedReference);
			}
			return result;
		}

		IDsDocument? FindDocument(LoadedAssembly assembly) {
			foreach (var document in GetDocuments()) {
				if (document.ModuleDef is not ModuleDefMD module)
					continue;
				if (string.Equals(document.Filename, assembly.Path, StringComparison.OrdinalIgnoreCase))
					return document;
				if (string.Equals(module.Assembly?.Name?.String, assembly.Id, StringComparison.OrdinalIgnoreCase))
					return document;
			}
			return null;
		}

		IDsDocument[] GetDocuments() {
			try {
				return documentService.GetDocuments();
			}
			catch {
				return Array.Empty<IDsDocument>();
			}
		}

		LoadedAssembly? TryGetSelectedAssembly() {
			try {
				var node = documentTabService.DocumentTreeView.TreeView.SelectedItem;
				var documentNode = node.GetDocumentNode();
				if (documentNode?.Document.ModuleDef is ModuleDefMD module)
					return ToLoadedAssembly(module, documentNode.Document.Filename);
			}
			catch {
				// The tree can only be read from the UI thread; fall back to the first document.
			}
			return null;
		}

		static bool Matches(ModuleDefMD module, string? filename, string name) {
			if (string.Equals(module.Assembly?.Name?.String, name, StringComparison.OrdinalIgnoreCase))
				return true;
			if (string.Equals(module.Name?.String, name, StringComparison.OrdinalIgnoreCase))
				return true;
			if (string.IsNullOrEmpty(filename))
				return false;
			if (string.Equals(filename, name, StringComparison.OrdinalIgnoreCase))
				return true;
			if (string.Equals(Path.GetFileName(filename), name, StringComparison.OrdinalIgnoreCase))
				return true;
			return string.Equals(Path.GetFileNameWithoutExtension(filename), name, StringComparison.OrdinalIgnoreCase);
		}

		static LoadedAssembly ToLoadedAssembly(ModuleDefMD module, string? filename) {
			var id = module.Assembly?.Name?.String;
			if (string.IsNullOrEmpty(id))
				id = module.Name?.String;
			if (string.IsNullOrEmpty(id))
				id = "module";
			return new LoadedAssembly(id!, filename ?? string.Empty, module);
		}

		public void Dispose() => fallback.Dispose();
	}
}
