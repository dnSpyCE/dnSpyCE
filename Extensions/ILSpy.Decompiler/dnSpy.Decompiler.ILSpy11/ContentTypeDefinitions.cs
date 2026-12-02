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

using System.ComponentModel.Composition;
using dnSpy.Contracts.Text;
using Microsoft.VisualStudio.Utilities;

namespace dnSpy.Decompiler.ILSpy11 {
	static class ContentTypesInternal11 {
		public const string DecompilerILSpy11 = "Decompiler ILSpy11";
		public const string CSharpILSpy11 = "C# ILSpy11";
		public const string ILILSpy11 = "IL ILSpy11";
	}

	static class ContentTypeDefinitions {
#pragma warning disable CS0169
		[Export]
		[Name(ContentTypesInternal11.DecompilerILSpy11)]
		[BaseDefinition(ContentTypes.DecompiledCode)]
		static readonly ContentTypeDefinition? DecompilerILSpy11ContentTypeDefinition;

		[Export]
		[Name(ContentTypesInternal11.CSharpILSpy11)]
		[BaseDefinition(ContentTypesInternal11.DecompilerILSpy11)]
		[BaseDefinition(ContentTypes.CSharp)]
		static readonly ContentTypeDefinition? CSharpILSpy11ContentTypeDefinition;

		[Export]
		[Name(ContentTypesInternal11.ILILSpy11)]
		[BaseDefinition(ContentTypesInternal11.DecompilerILSpy11)]
		static readonly ContentTypeDefinition? ILILSpy11ContentTypeDefinition;
#pragma warning restore CS0169
	}
}
