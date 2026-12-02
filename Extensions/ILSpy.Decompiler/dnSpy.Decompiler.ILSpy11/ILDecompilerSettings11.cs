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
using dnSpy.Contracts.Decompiler;
using dnSpy.Decompiler.Settings;

namespace dnSpy.Decompiler.ILSpy11 {
	/// <summary>
	/// Options for the IL (ILSpy 11) view, mapped to <c>MethodBodyDisassembler</c> properties.
	/// </summary>
	sealed class ILDecompilerSettings11 : DecompilerSettingsBase {
		public static readonly ILDecompilerSettings11 Instance = new ILDecompilerSettings11();

		readonly Dictionary<string, bool> values;
		readonly IDecompilerOption[] options;

		public IReadOnlyDictionary<string, bool> OptionValues => values;

		int version;
		public override int Version => version;
		public override event EventHandler? VersionChanged;
		public override IEnumerable<IDecompilerOption> Options => options;

		ILDecompilerSettings11() {
			values = new Dictionary<string, bool>(StringComparer.Ordinal) {
				{ "detect-control-structure", false },
				{ "show-sequence-points", false },
				{ "show-metadata-tokens", true },
				{ "show-metadata-tokens-base10", false },
				{ "show-raw-rva", false },
			};
			options = new IDecompilerOption[] {
				CreateOption(new Guid("6E1B2C3D-0001-4A5B-8C7D-0E1F2A3B4C5D"), "detect-control-structure", "检测控制流结构"),
				CreateOption(new Guid("6E1B2C3D-0002-4A5B-8C7D-0E1F2A3B4C5D"), "show-sequence-points", "显示序列点"),
				CreateOption(new Guid("6E1B2C3D-0003-4A5B-8C7D-0E1F2A3B4C5D"), "show-metadata-tokens", "显示元数据 token"),
				CreateOption(new Guid("6E1B2C3D-0004-4A5B-8C7D-0E1F2A3B4C5D"), "show-metadata-tokens-base10", "元数据 token 使用十进制"),
				CreateOption(new Guid("6E1B2C3D-0005-4A5B-8C7D-0E1F2A3B4C5D"), "show-raw-rva", "显示原始 RVA 和字节"),
			};
		}

		IDecompilerOption CreateOption(Guid guid, string name, string description) =>
			new DecompilerOption<bool>(guid, () => GetValue(name), value => SetValue(name, value)) {
				Name = name,
				Description = description,
			};

		bool GetValue(string name) => values.TryGetValue(name, out bool value) && value;

		void SetValue(string name, bool value) {
			if (values.TryGetValue(name, out bool oldValue) && oldValue == value)
				return;
			values[name] = value;
			version++;
			VersionChanged?.Invoke(this, EventArgs.Empty);
		}

		public override DecompilerSettingsBase Clone() {
			var clone = new ILDecompilerSettings11();
			foreach (var kv in values)
				clone.values[kv.Key] = kv.Value;
			return clone;
		}

		public override bool Equals(object? obj) {
			if (obj is not ILDecompilerSettings11 other || values.Count != other.values.Count)
				return false;
			foreach (var kv in values) {
				if (!other.values.TryGetValue(kv.Key, out bool value) || value != kv.Value)
					return false;
			}
			return true;
		}

		public override int GetHashCode() {
			int hashCode = 0;
			foreach (var kv in values)
				hashCode ^= kv.Key.GetHashCode() ^ (kv.Value ? 1 : 0);
			return hashCode;
		}
	}
}
