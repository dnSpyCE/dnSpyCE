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
using System.ComponentModel.Composition;
using System.Linq;
using dnSpy.Contracts.Decompiler;
using dnSpy.Mcp;

namespace dnSpy.Mcp.Extension {
	/// <summary>
	/// BAML support backed by the MEF-exported <see cref="IBamlDecompiler"/> instances.
	/// </summary>
	[Export(typeof(IBamlSupport))]
	sealed class BamlSupport : IBamlSupport {
		[ImportMany]
		IEnumerable<Lazy<IBamlDecompiler>> BamlDecompilers { get; set; } = Array.Empty<Lazy<IBamlDecompiler>>();

		public string ListBamlResources(LoadedAssembly assembly) => BamlResources.FormatList(assembly);

		public string DecompileBaml(LoadedAssembly assembly, string resourceName) {
			var decompiler = BamlDecompilers.Select(x => x.Value).FirstOrDefault();
			if (decompiler is null)
				throw new McpToolException(McpErrorCode.Unsupported, "No IBamlDecompiler export is available.");
			return BamlResources.Decompile(decompiler, assembly, resourceName);
		}
	}
}
