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
using System.Linq;
using System.Windows;
using dnSpy.Contracts.Decompiler;
using dnSpy.Contracts.Documents;
using dnSpy.Contracts.Documents.TreeView;
using dnSpy.Contracts.Images;
using dnSpy.Contracts.Text;
using dnSpy.Contracts.TreeView;
using dnSpy.TreeView;

namespace dnSpy.Documents.TreeView {
	sealed class FolderDocumentNodeImpl : FolderDocumentNode {
		public FolderDocumentNodeImpl(DsFolderDocument document)
			: base(document) {
		}

		public override Guid Guid => new Guid(DocumentTreeViewConstants.FOLDER_NODE_GUID);
		protected override ImageReference GetIcon(IDotNetImageService dnImgMgr) => DsImages.FolderClosed;
		protected override ImageReference? GetExpandedIcon(IDotNetImageService dnImgMgr) => DsImages.FolderOpened;

		protected override void WriteCore(ITextColorWriter output, IDecompiler decompiler, DocumentNodeWriteOptions options) =>
			output.Write(BoxedTextColor.Text, Document.Filename);

		// Folders aren't .NET files, but they must never be hidden by the search filter,
		// otherwise the documents inside them couldn't be shown.
		public override FilterType GetFilterType(IDocumentTreeNodeFilter filter) => FilterType.Visible;

		public override bool CanDrop(DragEventArgs e, int index) {
			if (!Context.CanDragAndDrop) {
				e.Effects = DragDropEffects.None;
				return false;
			}

			var nodes = GetDraggedNodes(e).Distinct().ToArray();
			if (nodes.Length == 0 || nodes.Any(a => !CanMoveToFolder(a, this))) {
				e.Effects = DragDropEffects.None;
				return false;
			}

			e.Effects = DragDropEffects.Move;
			return true;
		}

		public override void Drop(DragEventArgs e, int index) {
			if (!Context.CanDragAndDrop)
				return;

			foreach (var node in GetDraggedNodes(e).Distinct().ToArray())
				MoveToFolder(node, this);
		}

		IEnumerable<DsDocumentNode> GetDraggedNodes(DragEventArgs e) {
			if (e.Data.GetDataPresent(DocumentTreeViewConstants.DATAFORMAT_DSDOCUMENTNODE)) {
				if (e.Data.GetData(DocumentTreeViewConstants.DATAFORMAT_DSDOCUMENTNODE) is DsDocumentNode node)
					yield return node;
				yield break;
			}

			if (e.Data.GetDataPresent(DocumentTreeViewConstants.DATAFORMAT_COPIED_ROOT_NODES)) {
				if (e.Data.GetData(DocumentTreeViewConstants.DATAFORMAT_COPIED_ROOT_NODES) is int[] indexes) {
					var children = Context.DocumentTreeView.TreeView.Root.Children;
					foreach (var index in indexes) {
						if ((uint)index < (uint)children.Count && children[index].Data is DsDocumentNode node)
							yield return node;
					}
				}
			}
		}

		internal static bool CanMoveToFolder(DsDocumentNode node, FolderDocumentNode folder) {
			if (node is null || folder is null)
				return false;
			if (ReferenceEquals(node, folder))
				return false;
			if (node.TreeNode.Parent == folder.TreeNode)
				return false;
			if (!(node is FolderDocumentNode) && node.Document is not IDsDotNetDocument && node.Document is not DsBundleDocument)
				return false;

			// Don't allow a folder to be moved into itself or one of its descendants.
			for (var p = folder.TreeNode.Parent; p is not null; p = p.Parent) {
				if (p.Data == node)
					return false;
			}

			return true;
		}

		internal static void MoveToFolder(DsDocumentNode node, FolderDocumentNode folder) {
			if (!CanMoveToFolder(node, folder))
				return;

			if (node.TreeNode.Parent?.Data is FolderDocumentNode oldFolder)
				oldFolder.Document.Children.Remove(node.Document);

			if (folder.Document.Children.IndexOf(node.Document) < 0)
				folder.Document.Children.Add(node.Document);

			MoveNode(node, folder);
			folder.TreeNode.IsExpanded = true;
		}

		internal static void MoveToRoot(DsDocumentNode node) {
			if (node is null)
				return;
			var treeView = node.Context.DocumentTreeView.TreeView;
			var root = treeView.Root;
			if (node.TreeNode.Parent == root)
				return;

			if (node.TreeNode.Parent?.Data is FolderDocumentNode oldFolder)
				oldFolder.Document.Children.Remove(node.Document);

			MoveNode(node, root.Data);
		}

		internal static void DeleteFolder(FolderDocumentNode folderNode) {
			if (folderNode is null)
				return;

			// Keep the contents: move all child documents back to the root.
			folderNode.TreeNode.EnsureChildrenLoaded();
			foreach (var child in folderNode.TreeNode.DataChildren.OfType<DsDocumentNode>().ToArray())
				MoveToRoot(child);

			// The folder must be a root node before it's removed from the document service.
			MoveToRoot(folderNode);
			folderNode.Context.DocumentTreeView.DocumentService.Remove(new IDsDocument[] { folderNode.Document });
		}

		static void MoveNode(DsDocumentNode node, TreeNodeData newParent) {
			var nodeImpl = (TreeNodeImpl)node.TreeNode;
			var newParentImpl = (TreeNodeImpl)newParent.TreeNode;
			nodeImpl.TreeView.MoveNode(nodeImpl, newParentImpl);
		}
	}
}
