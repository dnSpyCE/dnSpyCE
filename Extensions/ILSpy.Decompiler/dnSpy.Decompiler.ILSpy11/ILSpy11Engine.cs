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
using System.IO;
using dnlib.DotNet;

namespace dnSpy.Decompiler.ILSpy11 {
	/// <summary>
	/// Prepares the module data and forwards the request to the isolated ILSpy 11 core assembly.
	/// </summary>
	sealed class ILSpy11Engine : IDisposable {
		readonly byte[]? image;
		readonly string fileName;
		readonly string? filePath;
		readonly IReadOnlyDictionary<string, bool> options;

		ILSpy11Engine(byte[]? image, string fileName, string? filePath, IReadOnlyDictionary<string, bool> options) {
			this.image = image;
			this.fileName = fileName;
			this.filePath = filePath;
			this.options = options;
		}

		public static ILSpy11Engine Create(ModuleDef module, IReadOnlyDictionary<string, bool> options) {
			if (module is null)
				throw new ArgumentNullException(nameof(module));
			if (options is null)
				throw new ArgumentNullException(nameof(options));

			byte[]? image = null;
			string? filePath = module.Location;
			if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) {
				filePath = null;
				var stream = new MemoryStream();
				module.Write(stream);
				image = stream.ToArray();
			}

			string name = string.IsNullOrEmpty(module.Name) ? "module.dll" : (string)module.Name;
			return new ILSpy11Engine(image, name, filePath, options);
		}

		public string DecompileType(TypeDef type) {
			if (type is null)
				throw new ArgumentNullException(nameof(type));
			return IsolatedIlSpy11.Instance.DecompileType(image, fileName, filePath, type.ReflectionFullName, options);
		}

		public string DecompileMember(uint memberToken) =>
			IsolatedIlSpy11.Instance.DecompileMember(image, fileName, filePath, memberToken, options);

		public string DisassembleType(TypeDef type) {
			if (type is null)
				throw new ArgumentNullException(nameof(type));
			return IsolatedIlSpy11.Instance.DisassembleType(image, fileName, filePath, type.MDToken.Raw, options);
		}

		public string DisassembleMember(TypeDef declaringType, uint memberToken) {
			if (declaringType is null)
				throw new ArgumentNullException(nameof(declaringType));
			return IsolatedIlSpy11.Instance.DisassembleMember(image, fileName, filePath, declaringType.MDToken.Raw, memberToken, options);
		}

		public void Dispose() { }
	}
}
