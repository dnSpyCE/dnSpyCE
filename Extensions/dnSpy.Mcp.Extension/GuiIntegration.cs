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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using dnlib.DotNet;
using dnSpy.Contracts.Documents;
using dnSpy.Contracts.Documents.Tabs;
using dnSpy.Contracts.Documents.TreeView;
using dnSpy.Mcp;

namespace dnSpy.Mcp.Extension {
	/// <summary>
	/// Implements <see cref="IGuiIntegration"/> on top of the document tree/tab services.
	/// Every call is marshaled to the WPF dispatcher.
	/// </summary>
	sealed class GuiIntegration : IGuiIntegration {
		readonly IDsDocumentService documentService;
		readonly IDocumentTabService documentTabService;
		readonly Action<string> log;

		public GuiIntegration(IDsDocumentService documentService, IDocumentTabService documentTabService, Action<string> log) {
			this.documentService = documentService ?? throw new ArgumentNullException(nameof(documentService));
			this.documentTabService = documentTabService ?? throw new ArgumentNullException(nameof(documentTabService));
			this.log = log;
		}

		public string ListOpenDocuments() => Run(() => {
			var documents = documentService.GetDocuments();
			var selected = TryGetSelectedDocument();
			var active = GetActiveDocuments();
			var sb = new StringBuilder();
			sb.AppendLine("Documents: " + documents.Length.ToString(CultureInfo.InvariantCulture));
			foreach (var document in documents) {
				var module = document.ModuleDef;
				if (module is null)
					continue;
				sb.Append("  ").Append(string.IsNullOrEmpty(document.Filename) ? "(in-memory)" : document.Filename);
				sb.Append(" | asm=").Append(document.AssemblyDef?.Name?.String ?? "-");
				sb.Append(" | module=").Append(module.Name?.String ?? "-");
				if (ReferenceEquals(document, selected))
					sb.Append(" | selected");
				if (active.Contains(document))
					sb.Append(" | active");
				sb.AppendLine();
			}
			if (selected is not null)
				sb.AppendLine("Selected: " + selected.Filename);
			return sb.ToString();
		});

		public string GetSelectedNode() => Run(() => {
			var node = documentTabService.DocumentTreeView.TreeView.SelectedItem as DocumentTreeNodeData;
			if (node is null)
				return "No node is selected in the document tree.";
			var sb = new StringBuilder();
			sb.AppendLine("NodeType: " + node.GetType().Name);
			sb.AppendLine("Text: " + SafeText(node));
			var document = node.GetDocumentNode()?.Document;
			if (document is not null)
				sb.AppendLine("Document: " + document.Filename);

			switch (node) {
			case NamespaceNode namespaceNode:
				sb.AppendLine("Namespace: " + namespaceNode.Name);
				break;
			case TypeNode typeNode:
				sb.AppendLine("Type: " + typeNode.TypeDef.FullName);
				sb.AppendLine("Token: 0x" + typeNode.TypeDef.MDToken.Raw.ToString("X8", CultureInfo.InvariantCulture));
				break;
			case MethodNode methodNode:
				sb.AppendLine("Method: " + methodNode.MethodDef.FullName);
				sb.AppendLine("Token: 0x" + methodNode.MethodDef.MDToken.Raw.ToString("X8", CultureInfo.InvariantCulture));
				break;
			case FieldNode fieldNode:
				sb.AppendLine("Field: " + fieldNode.FieldDef.FullName);
				sb.AppendLine("Token: 0x" + fieldNode.FieldDef.MDToken.Raw.ToString("X8", CultureInfo.InvariantCulture));
				break;
			case PropertyNode propertyNode:
				sb.AppendLine("Property: " + propertyNode.PropertyDef.FullName);
				sb.AppendLine("Token: 0x" + propertyNode.PropertyDef.MDToken.Raw.ToString("X8", CultureInfo.InvariantCulture));
				break;
			case EventNode eventNode:
				sb.AppendLine("Event: " + eventNode.EventDef.FullName);
				sb.AppendLine("Token: 0x" + eventNode.EventDef.MDToken.Raw.ToString("X8", CultureInfo.InvariantCulture));
				break;
			case DsDocumentNode documentNode:
				sb.AppendLine("Document: " + documentNode.Document.Filename);
				break;
			}
			return sb.ToString();
		});

		public string GetActiveTab() => Run(() => {
			var tab = documentTabService.ActiveTab;
			if (tab is null)
				return "No active tab.";
			var content = tab.Content;
			var sb = new StringBuilder();
			sb.AppendLine("Title: " + content.Title);
			sb.AppendLine("Content: " + content.GetType().Name);
			var nodes = content.Nodes.ToList();
			sb.AppendLine("Nodes: " + nodes.Count.ToString(CultureInfo.InvariantCulture));
			foreach (var node in nodes.Take(10)) {
				var document = node.GetDocumentNode()?.Document;
				sb.AppendLine("  " + node.GetType().Name + " | " + SafeText(node) +
					(document is null ? string.Empty : " | " + document.Filename));
			}
			return sb.ToString();
		});

		public string NavigateTo(string? assembly, string? type, string? method, string? field, string? token) => Run(() => {
			var document = FindDocument(assembly);
			var module = document?.ModuleDef;
			if (module is null)
				throw new McpToolException(McpErrorCode.NotFound,
					assembly is null ? "No document is open in the GUI." : "Assembly '" + assembly + "' isn't open in the GUI.");

			object target;
			string description;
			if (!string.IsNullOrEmpty(token)) {
				if (!TryParseToken(token!, out uint raw))
					throw new McpToolException(McpErrorCode.InvalidArgument, "Invalid token '" + token + "'.");
				var resolved = module.ResolveToken(raw);
				if (resolved is null)
					throw new McpToolException(McpErrorCode.NotFound,
						"Token " + token + " couldn't be resolved in '" + module.Name + "'.");
				target = resolved;
				description = Describe(resolved);
			}
			else if (!string.IsNullOrEmpty(type)) {
				var typeDef = AssemblySession.TryResolveType(module, type!, out var error);
				if (typeDef is null)
					throw new McpToolException(McpErrorCode.NotFound, error ?? ("Type '" + type + "' not found."));
				if (!string.IsNullOrEmpty(method)) {
					var methodDef = AssemblySession.TryResolveMethod(typeDef, method!, out error);
					if (methodDef is null)
						throw new McpToolException(McpErrorCode.NotFound, error ?? ("Method '" + method + "' not found."));
					target = methodDef;
					description = methodDef.FullName;
				}
				else if (!string.IsNullOrEmpty(field)) {
					var fieldDef = typeDef.Fields.FirstOrDefault(f => string.Equals(f.Name.String, field, StringComparison.Ordinal)) ??
						typeDef.Fields.FirstOrDefault(f => string.Equals(f.Name.String, field, StringComparison.OrdinalIgnoreCase));
					if (fieldDef is null)
						throw new McpToolException(McpErrorCode.NotFound, "Field '" + field + "' not found in '" + typeDef.FullName + "'.");
					target = fieldDef;
					description = fieldDef.FullName;
				}
				else {
					target = typeDef;
					description = typeDef.FullName;
				}
			}
			else
				throw new McpToolException(McpErrorCode.InvalidArgument, "Provide 'token' or 'type'.");

			documentTabService.FollowReference(target, false, true);
			return "Focused '" + description + "' in the GUI.";
		});

		public string OpenDocument(string path) => Run(() => {
			var fullPath = Path.GetFullPath(path);
			if (!File.Exists(fullPath))
				throw new McpToolException(McpErrorCode.NotFound, "File not found: " + fullPath);
			var document = documentService.TryGetOrCreate(DsDocumentInfo.CreateDocument(fullPath), false);
			if (document is null)
				throw new McpToolException(McpErrorCode.NotFound, "The GUI couldn't create a document for '" + fullPath + "'.");
			documentTabService.FollowReference(document, false, true);
			return "Opened '" + document.Filename + "' in the GUI.";
		});

		public string GoToOffset(string? assembly, uint? rva, uint? fileOffset) => Run(() => {
			if (rva is null && fileOffset is null)
				throw new McpToolException(McpErrorCode.InvalidArgument, "Provide 'rva' or 'file_offset'.");
			var document = FindDocument(assembly);
			if (document is null || string.IsNullOrEmpty(document.Filename))
				throw new McpToolException(McpErrorCode.NotFound, "No matching file document is open in the GUI.");

			var image = PePatcher.PeImage.Load(document.Filename);
			uint offset = fileOffset ?? image.RvaToFileOffset(rva!.Value);
			uint mappedRva = rva ?? image.FileOffsetToRva(offset);
			documentTabService.FollowReference(document, false, true);

			var sb = new StringBuilder();
			sb.AppendLine("Document: " + document.Filename);
			sb.AppendLine("RVA: 0x" + mappedRva.ToString("X8", CultureInfo.InvariantCulture));
			sb.AppendLine("FileOffset: 0x" + offset.ToString("X8", CultureInfo.InvariantCulture));
			sb.AppendLine("UNSUPPORTED: the public dnSpy contract doesn't expose hex-view caret positioning; " +
				"the document was opened/reused instead.");
			return sb.ToString();
		});

		public string RefreshDocument(string? assembly) => Run(() => {
			var document = FindDocument(assembly);
			if (document is null)
				throw new McpToolException(McpErrorCode.NotFound,
					assembly is null ? "No document is open in the GUI." : "Assembly '" + assembly + "' isn't open in the GUI.");
			documentTabService.RefreshModifiedDocument(document);
			documentTabService.Refresh<DocumentTreeNodeData>();
			return "Refreshed '" + document.Filename + "'.";
		});

		IDsDocument? TryGetSelectedDocument() {
			var node = documentTabService.DocumentTreeView.TreeView.SelectedItem;
			return node?.GetDocumentNode()?.Document;
		}

		HashSet<IDsDocument> GetActiveDocuments() {
			var set = new HashSet<IDsDocument>();
			var tab = documentTabService.ActiveTab;
			if (tab is null)
				return set;
			foreach (var node in tab.Content.Nodes) {
				var document = node.GetDocumentNode()?.Document;
				if (document is not null)
					set.Add(document);
			}
			return set;
		}

		IDsDocument? FindDocument(string? assembly) {
			var documents = documentService.GetDocuments();
			if (string.IsNullOrEmpty(assembly)) {
				var selected = TryGetSelectedDocument();
				if (selected?.ModuleDef is not null)
					return selected;
				foreach (var document in documents) {
					if (document.ModuleDef is not null)
						return document;
				}
				return null;
			}

			foreach (var document in documents) {
				if (document.ModuleDef is null)
					continue;
				if (string.Equals(document.AssemblyDef?.Name?.String, assembly, StringComparison.OrdinalIgnoreCase))
					return document;
				if (string.Equals(document.ModuleDef.Name?.String, assembly, StringComparison.OrdinalIgnoreCase))
					return document;
				if (string.Equals(document.Filename, assembly, StringComparison.OrdinalIgnoreCase))
					return document;
				if (string.Equals(Path.GetFileName(document.Filename), assembly, StringComparison.OrdinalIgnoreCase))
					return document;
				if (string.Equals(Path.GetFileNameWithoutExtension(document.Filename), assembly, StringComparison.OrdinalIgnoreCase))
					return document;
			}
			return null;
		}

		T Run<T>(Func<T> func) {
			var dispatcher = Application.Current?.Dispatcher;
			if (dispatcher is null)
				throw new McpToolException(McpErrorCode.NotGui, "The dnSpyCE GUI dispatcher isn't available.");
			if (dispatcher.CheckAccess())
				return func();

			var operation = dispatcher.InvokeAsync(func);
			try {
				var status = operation.Wait(TimeSpan.FromSeconds(10));
				if (status != System.Windows.Threading.DispatcherOperationStatus.Completed)
					throw new McpToolException(McpErrorCode.Internal, "GUI thread timeout (" + status + ").");
				return operation.Result;
			}
			catch (AggregateException ex) when (ex.InnerException is McpToolException toolException) {
				throw toolException;
			}
			catch (AggregateException ex) {
				throw new McpToolException(McpErrorCode.Internal,
					ex.InnerException is null ? ex.Message : ex.InnerException.Message);
			}
		}

		string SafeText(DocumentTreeNodeData node) {
			try {
				return node.ToString();
			}
			catch (Exception ex) {
				log?.Invoke("GetSelectedNode text error: " + ex.Message);
				return node.GetType().Name;
			}
		}

		static string Describe(object value) {
			if (value is IMemberDef member)
				return member.FullName;
			return value.ToString() ?? value.GetType().Name;
		}

		static bool TryParseToken(string text, out uint token) {
			token = 0;
			var value = (text ?? string.Empty).Trim();
			if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
				return uint.TryParse(value.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out token);
			if (value.StartsWith("#", StringComparison.Ordinal))
				return uint.TryParse(value.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out token);
			return uint.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out token);
		}
	}
}
