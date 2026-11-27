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
using System.Text;

namespace dnSpy.Mcp {
	/// <summary>
	/// Minimal PE reader/writer used by <c>patch_bytes</c> and offset tools. Patches are always
	/// written to a copy, never to the loaded source file.
	/// </summary>
	public static class PePatcher {
		public sealed class Section {
			public string Name = string.Empty;
			public uint VirtualSize;
			public uint VirtualAddress;
			public uint SizeOfRawData;
			public uint PointerToRawData;
		}

		public sealed class PeImage {
			public byte[] Bytes = Array.Empty<byte>();
			public bool IsPe32Plus;
			public uint SizeOfHeaders;
			public List<Section> Sections = new List<Section>();

			public static PeImage Load(string path) {
				if (!File.Exists(path))
					throw new McpToolException(McpErrorCode.NotFound, "File not found: " + path);
				var bytes = File.ReadAllBytes(path);
				var image = new PeImage { Bytes = bytes };
				image.Parse(path);
				return image;
			}

			void Parse(string path) {
				if (Bytes.Length < 0x40 || Bytes[0] != (byte)'M' || Bytes[1] != (byte)'Z')
					throw new McpToolException(McpErrorCode.InvalidArgument, "Not a PE file (missing MZ header): " + path);

				int peOffset = BitConverter.ToInt32(Bytes, 0x3C);
				if (peOffset < 0 || peOffset + 24 > Bytes.Length)
					throw new McpToolException(McpErrorCode.InvalidArgument, "Invalid PE header offset in " + path);
				if (Bytes[peOffset] != (byte)'P' || Bytes[peOffset + 1] != (byte)'E' ||
					Bytes[peOffset + 2] != 0 || Bytes[peOffset + 3] != 0)
					throw new McpToolException(McpErrorCode.InvalidArgument, "Not a PE file (missing PE signature): " + path);

				int coff = peOffset + 4;
				int numberOfSections = BitConverter.ToUInt16(Bytes, coff + 2);
				int sizeOfOptionalHeader = BitConverter.ToUInt16(Bytes, coff + 16);
				int optional = coff + 20;
				if (optional + sizeOfOptionalHeader > Bytes.Length)
					throw new McpToolException(McpErrorCode.InvalidArgument, "Truncated optional header in " + path);

				ushort magic = BitConverter.ToUInt16(Bytes, optional);
				if (magic == 0x10B)
					IsPe32Plus = false;
				else if (magic == 0x20B) {
					IsPe32Plus = true;
				}
				else
					throw new McpToolException(McpErrorCode.InvalidArgument,
						"Unknown optional header magic 0x" + magic.ToString("X4", CultureInfo.InvariantCulture) + " in " + path);

				SizeOfHeaders = BitConverter.ToUInt32(Bytes, optional + 60);

				int sectionHeaders = optional + sizeOfOptionalHeader;
				for (int i = 0; i < numberOfSections; i++) {
					int offset = sectionHeaders + i * 40;
					if (offset + 40 > Bytes.Length)
						throw new McpToolException(McpErrorCode.InvalidArgument, "Truncated section table in " + path);
					var section = new Section {
						Name = Encoding.ASCII.GetString(Bytes, offset, 8).TrimEnd('\0'),
						VirtualSize = BitConverter.ToUInt32(Bytes, offset + 8),
						VirtualAddress = BitConverter.ToUInt32(Bytes, offset + 12),
						SizeOfRawData = BitConverter.ToUInt32(Bytes, offset + 16),
						PointerToRawData = BitConverter.ToUInt32(Bytes, offset + 20),
					};
					Sections.Add(section);
				}
			}

			public uint RvaToFileOffset(uint rva) {
				if (rva < SizeOfHeaders && rva < Bytes.Length)
					return rva;
				foreach (var section in Sections) {
					uint size = Math.Max(section.VirtualSize, section.SizeOfRawData);
					if (rva >= section.VirtualAddress && rva < section.VirtualAddress + size) {
						uint offset = rva - section.VirtualAddress + section.PointerToRawData;
						if (offset >= Bytes.Length)
							break;
						return offset;
					}
				}
				throw new McpToolException(McpErrorCode.InvalidArgument,
					"RVA 0x" + rva.ToString("X8", CultureInfo.InvariantCulture) + " isn't mapped by any section.");
			}

			public uint FileOffsetToRva(uint fileOffset) {
				if (fileOffset < SizeOfHeaders && fileOffset < Bytes.Length)
					return fileOffset;
				foreach (var section in Sections) {
					if (fileOffset >= section.PointerToRawData &&
						fileOffset < section.PointerToRawData + section.SizeOfRawData)
						return fileOffset - section.PointerToRawData + section.VirtualAddress;
				}
				throw new McpToolException(McpErrorCode.InvalidArgument,
					"File offset 0x" + fileOffset.ToString("X8", CultureInfo.InvariantCulture) + " isn't inside any section.");
			}
		}

		public sealed class PatchResult {
			public uint Rva;
			public uint FileOffset;
			public int ByteCount;
			public string OutputPath = string.Empty;
		}

		public static string DefaultOutputPath(string sourcePath) {
			var dir = Path.GetDirectoryName(Path.GetFullPath(sourcePath)) ?? string.Empty;
			var name = Path.GetFileNameWithoutExtension(sourcePath);
			var ext = Path.GetExtension(sourcePath);
			return Path.Combine(dir, name + ".patched" + ext);
		}

		/// <summary>
		/// Refuses to overwrite <paramref name="sourcePath"/> and (unless overwrite) existing files.
		/// </summary>
		public static void EnsureOutputPath(string sourcePath, string outputPath, bool overwrite) {
			var full = Path.GetFullPath(outputPath);
			if (string.Equals(full, Path.GetFullPath(sourcePath), StringComparison.OrdinalIgnoreCase))
				throw new McpToolException(McpErrorCode.IoError, "Refusing to overwrite the loaded source file: " + full);
			if (File.Exists(full) && !overwrite)
				throw new McpToolException(McpErrorCode.IoError,
					"Output file already exists: " + full + ". Pass overwrite=true to replace it.");
		}

		/// <summary>
		/// Patches bytes into a copy of <paramref name="sourcePath"/>.
		/// </summary>
		public static PatchResult Patch(string sourcePath, uint? rva, uint? fileOffset, byte[] bytes, string? outputPath, bool overwrite) {
			if (bytes is null || bytes.Length == 0)
				throw new McpToolException(McpErrorCode.InvalidArgument, "'hex' decoded to zero bytes.");
			if (rva is null && fileOffset is null)
				throw new McpToolException(McpErrorCode.InvalidArgument, "Provide 'rva' or 'file_offset'.");

			var image = PeImage.Load(sourcePath);
			uint offset = fileOffset ?? image.RvaToFileOffset(rva!.Value);
			uint mappedRva = rva ?? image.FileOffsetToRva(offset);
			if (offset + bytes.Length > image.Bytes.Length)
				throw new McpToolException(McpErrorCode.InvalidArgument,
					"Patch range 0x" + offset.ToString("X8", CultureInfo.InvariantCulture) + " + " +
					bytes.Length.ToString(CultureInfo.InvariantCulture) + " bytes exceeds the file size.");

			var target = outputPath ?? DefaultOutputPath(sourcePath);
			EnsureOutputPath(sourcePath, target, overwrite);
			var data = (byte[])image.Bytes.Clone();
			Buffer.BlockCopy(bytes, 0, data, (int)offset, bytes.Length);
			try {
				File.WriteAllBytes(Path.GetFullPath(target), data);
			}
			catch (Exception ex) {
				throw new McpToolException(McpErrorCode.IoError, "Couldn't write '" + target + "': " + ex.Message, ex);
			}

			return new PatchResult {
				Rva = mappedRva,
				FileOffset = offset,
				ByteCount = bytes.Length,
				OutputPath = Path.GetFullPath(target),
			};
		}

		/// <summary>
		/// Parses hex text such as "4D 5A", "4d5a", "0x4D,0x5A" or "\x4D\x5A".
		/// </summary>
		public static byte[] ParseHex(string text) {
			if (string.IsNullOrWhiteSpace(text))
				throw new McpToolException(McpErrorCode.InvalidArgument, "'hex' is empty.");
			var cleaned = text.Replace("0x", string.Empty).Replace("0X", string.Empty);
			var sb = new StringBuilder(cleaned.Length);
			foreach (char c in cleaned) {
				if (char.IsWhiteSpace(c) || c == ',' || c == '-' || c == '_' || c == '\\' || c == 'x' || c == 'X')
					continue;
				if (!Uri.IsHexDigit(c))
					throw new McpToolException(McpErrorCode.InvalidArgument, "Invalid hex character '" + c + "'.");
				sb.Append(c);
			}
			if (sb.Length == 0)
				throw new McpToolException(McpErrorCode.InvalidArgument, "'hex' contains no bytes.");
			if ((sb.Length & 1) != 0)
				throw new McpToolException(McpErrorCode.InvalidArgument, "'hex' must contain an even number of digits.");
			var bytes = new byte[sb.Length / 2];
			for (int i = 0; i < bytes.Length; i++)
				bytes[i] = byte.Parse(sb.ToString(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
			return bytes;
		}
	}
}
