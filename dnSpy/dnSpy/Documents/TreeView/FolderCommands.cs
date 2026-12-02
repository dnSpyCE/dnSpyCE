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
using System.Linq;
using dnSpy.Contracts.App;
using dnSpy.Contracts.Documents;
using dnSpy.Contracts.Documents.TreeView;
using dnSpy.Contracts.Images;
using dnSpy.Contracts.Menus;
using dnSpy.Contracts.TreeView;

namespace dnSpy.Documents.TreeView {
	static class FolderCommandHelper {
		public static bool IsDocumentTreeViewContext(IMenuItemContext context) =>
			context.CreatorObject.Guid == new Guid(MenuConstants.GUIDOBJ_DOCUMENTS_TREEVIEW_GUID);

		public static TreeNodeData[] GetNodes(IMenuItemContext context) {
			if (!IsDocumentTreeViewContext(context))
				return Array.Empty<TreeNodeData>();
			return context.Find<TreeNodeData[]>() ?? Array.Empty<TreeNodeData>();
		}

		public static FolderDocumentNode? GetFolderNode(IMenuItemContext context) {
			var nodes = GetNodes(context);
			return nodes.Length == 1 ? nodes[0] as FolderDocumentNode : null;
		}

		public static bool IsFolderSelected(IMenuItemContext context) =>
			GetNodes(context).Any(a => a is FolderDocumentNode);

		public static string? VerifyFolderName(string? name) =>
			string.IsNullOrWhiteSpace(name) ? "文件夹名称不能为空" : null;
	}

	[ExportMenuItem(Header = "新建文件夹", Icon = DsImagesAttribute.FolderClosed, Group = MenuConstants.GROUP_CTX_DOCUMENTS_OTHER, Order = 0)]
	sealed class NewFolderCommand : MenuItemBase {
		readonly IDocumentTreeView documentTreeView;
		readonly IMessageBoxService messageBoxService;

		[ImportingConstructor]
		NewFolderCommand(IDocumentTreeView documentTreeView, IMessageBoxService messageBoxService) {
			this.documentTreeView = documentTreeView;
			this.messageBoxService = messageBoxService;
		}

		public override bool IsVisible(IMenuItemContext context) => FolderCommandHelper.IsDocumentTreeViewContext(context);

		public override void Execute(IMenuItemContext context) {
			var name = messageBoxService.Ask<string>("文件夹名称：", GetDefaultFolderName(), "新建文件夹", verifier: FolderCommandHelper.VerifyFolderName);
			if (name is null)
				return;

			var document = new DsFolderDocument(name);
			documentTreeView.DocumentService.ForceAdd(document, false, null);
			var node = documentTreeView.FindNode(document);
			if (node is not null)
				documentTreeView.TreeView.SelectItems(new[] { node });
		}

		string GetDefaultFolderName() {
			var names = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
			foreach (var document in documentTreeView.DocumentService.GetDocuments()) {
				if (document is DsFolderDocument folderDocument)
					names.Add(folderDocument.Filename);
			}

			const string baseName = "新建文件夹";
			if (!names.Contains(baseName))
				return baseName;
			for (int i = 2; ; i++) {
				var name = $"{baseName} ({i})";
				if (!names.Contains(name))
					return name;
			}
		}
	}

	[ExportMenuItem(Header = "重命名", Icon = DsImagesAttribute.Edit, Group = MenuConstants.GROUP_CTX_DOCUMENTS_OTHER, Order = 10)]
	sealed class RenameFolderCommand : MenuItemBase {
		readonly IMessageBoxService messageBoxService;

		[ImportingConstructor]
		RenameFolderCommand(IMessageBoxService messageBoxService) => this.messageBoxService = messageBoxService;

		public override bool IsVisible(IMenuItemContext context) => FolderCommandHelper.GetFolderNode(context) is not null;

		public override void Execute(IMenuItemContext context) {
			var node = FolderCommandHelper.GetFolderNode(context);
			if (node is null)
				return;

			var name = messageBoxService.Ask<string>("文件夹名称：", node.Document.Filename, "重命名", verifier: FolderCommandHelper.VerifyFolderName);
			if (name is null)
				return;

			node.Document.Filename = name;
			node.TreeNode.RefreshUI();
		}
	}

	[ExportMenuItem(Header = "删除文件夹", Icon = DsImagesAttribute.RemoveCommand, Group = MenuConstants.GROUP_CTX_DOCUMENTS_OTHER, Order = 20)]
	sealed class DeleteFolderCommand : MenuItemBase {
		public override bool IsVisible(IMenuItemContext context) => FolderCommandHelper.IsFolderSelected(context);

		public override void Execute(IMenuItemContext context) {
			foreach (var node in FolderCommandHelper.GetNodes(context).OfType<FolderDocumentNode>().ToArray())
				FolderDocumentNodeImpl.DeleteFolder(node);
		}
	}
}
