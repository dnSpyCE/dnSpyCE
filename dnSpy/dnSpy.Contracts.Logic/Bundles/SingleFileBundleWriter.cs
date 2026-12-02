using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace dnSpy.Contracts.Bundles {
	/// <summary>
	/// Writes updated entries back to a .NET single file bundle.
	/// </summary>
	public static class SingleFileBundleWriter {
		// 32 byte SHA-256 for ".net core bundle"
		static readonly byte[] bundleSignature = {
			0x8b, 0x12, 0x02, 0xb9, 0x6a, 0x61, 0x20, 0x38,
			0x72, 0x7b, 0x93, 0x02, 0x14, 0xd7, 0xa0, 0x32,
			0x13, 0xf5, 0xb9, 0xe6, 0xef, 0xae, 0x33, 0x18,
			0xee, 0x3b, 0x2d, 0xce, 0x24, 0xb3, 0x6a, 0xae
		};

		const int signatureSize = 32;
		const int headerOffsetSize = 8;

		sealed class EntryInfo {
			public long Offset;
			public long Size;
			public long CompressedSize;
			public BundleEntryType Type;
			public string RelativePath = string.Empty;
		}

		sealed class BundleInfo {
			public uint MajorVersion;
			public uint MinorVersion;
			public string BundleID = string.Empty;
			public long DepsJsonOffset;
			public long DepsJsonSize;
			public long RuntimeConfigJsonOffset;
			public long RuntimeConfigJsonSize;
			public ulong Flags;
			public EntryInfo[] Entries = Array.Empty<EntryInfo>();
		}

		/// <summary>
		/// Replaces bundle entries. The entries are identified by <see cref="BundleEntry.RelativePath"/>.
		/// </summary>
		/// <param name="bundleFilename">Path to the single file bundle</param>
		/// <param name="updatedEntries">Updated entry data, keyed by entry</param>
		public static void Write(string bundleFilename, IReadOnlyDictionary<BundleEntry, byte[]> updatedEntries) {
			if (bundleFilename is null)
				throw new ArgumentNullException(nameof(bundleFilename));
			if (updatedEntries is null)
				throw new ArgumentNullException(nameof(updatedEntries));

			var entries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
			foreach (var kvp in updatedEntries) {
				if (kvp.Key is null)
					throw new ArgumentException("Entry is null", nameof(updatedEntries));
				if (kvp.Value is null)
					throw new ArgumentException($"Entry data is null: {kvp.Key.RelativePath}", nameof(updatedEntries));
				entries[kvp.Key.RelativePath] = kvp.Value;
			}
			Write(bundleFilename, entries);
		}

		/// <summary>
		/// Replaces bundle entries. The entries are identified by their relative path.
		/// </summary>
		/// <param name="bundleFilename">Path to the single file bundle</param>
		/// <param name="updatedEntries">Updated entry data, keyed by relative path</param>
		public static void Write(string bundleFilename, IReadOnlyDictionary<string, byte[]> updatedEntries) {
			if (bundleFilename is null)
				throw new ArgumentNullException(nameof(bundleFilename));
			if (updatedEntries is null)
				throw new ArgumentNullException(nameof(updatedEntries));
			foreach (var kvp in updatedEntries) {
				if (kvp.Key is null)
					throw new ArgumentException("Relative path is null", nameof(updatedEntries));
				if (kvp.Value is null)
					throw new ArgumentException($"Entry data is null: {kvp.Key}", nameof(updatedEntries));
			}

			var data = File.ReadAllBytes(bundleFilename);
			if (!TryFindBundleHeader(data, out int signatureOffset, out long headerOffset))
				throw new InvalidDataException("Not a valid .NET single file bundle");

			var info = ReadBundleInfo(data, headerOffset);
			if (info.MajorVersion < 2 || info.MajorVersion > 6)
				throw new NotSupportedException($"Unsupported bundle version {info.MajorVersion}.{info.MinorVersion}");

			int dataStart = signatureOffset + signatureSize;
			var newOffsets = new long[info.Entries.Length];
			var newSizes = new long[info.Entries.Length];
			var newCompressedSizes = new long[info.Entries.Length];

			using (var output = new MemoryStream(data.Length)) {
				output.Write(data, 0, dataStart);

				for (int i = 0; i < info.Entries.Length; i++) {
					var entry = info.Entries[i];
					byte[]? newData = null;
					updatedEntries.TryGetValue(entry.RelativePath, out newData);

					newOffsets[i] = output.Position;
					if (newData is not null) {
						// Modified entries are always written as uncompressed data
						newSizes[i] = newData.Length;
						newCompressedSizes[i] = 0;
						output.Write(newData, 0, newData.Length);
					}
					else {
						long storedSize = entry.CompressedSize != 0 ? entry.CompressedSize : entry.Size;
						if (entry.Offset < 0 || storedSize < 0 || entry.Offset + storedSize > data.Length)
							throw new InvalidDataException($"Invalid bundle entry: {entry.RelativePath}");
						newSizes[i] = entry.Size;
						newCompressedSizes[i] = entry.CompressedSize;
						output.Write(data, (int)entry.Offset, (int)storedSize);
					}
				}

				long newDepsJsonOffset = info.DepsJsonOffset;
				long newDepsJsonSize = info.DepsJsonSize;
				long newRuntimeConfigJsonOffset = info.RuntimeConfigJsonOffset;
				long newRuntimeConfigJsonSize = info.RuntimeConfigJsonSize;
				if (info.MajorVersion >= 2) {
					int index = FindEntryIndex(info.Entries, info.DepsJsonOffset, BundleEntryType.DepsJson);
					if (index >= 0) {
						newDepsJsonOffset = newOffsets[index];
						if (updatedEntries.ContainsKey(info.Entries[index].RelativePath))
							newDepsJsonSize = newSizes[index];
					}
					index = FindEntryIndex(info.Entries, info.RuntimeConfigJsonOffset, BundleEntryType.RuntimeConfigJson);
					if (index >= 0) {
						newRuntimeConfigJsonOffset = newOffsets[index];
						if (updatedEntries.ContainsKey(info.Entries[index].RelativePath))
							newRuntimeConfigJsonSize = newSizes[index];
					}
				}

				long newHeaderOffset = output.Position;
				using (var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true)) {
					writer.Write(info.MajorVersion);
					writer.Write(info.MinorVersion);
					writer.Write(info.Entries.Length);
					writer.Write(info.BundleID ?? string.Empty);
					if (info.MajorVersion >= 2) {
						writer.Write(newDepsJsonOffset);
						writer.Write(newDepsJsonSize);
						writer.Write(newRuntimeConfigJsonOffset);
						writer.Write(newRuntimeConfigJsonSize);
						writer.Write(info.Flags);
					}

					for (int i = 0; i < info.Entries.Length; i++) {
						var entry = info.Entries[i];
						writer.Write(newOffsets[i]);
						writer.Write(newSizes[i]);
						if (info.MajorVersion >= 6)
							writer.Write(newCompressedSizes[i]);
						writer.Write((byte)entry.Type);
						writer.Write(entry.RelativePath ?? string.Empty);
					}
				}

				var newData2 = output.ToArray();
				WriteInt64LittleEndian(newData2, signatureOffset - headerOffsetSize, newHeaderOffset);
				WriteFileAtomically(bundleFilename, newData2);
			}
		}

		static int FindEntryIndex(EntryInfo[] entries, long offset, BundleEntryType type) {
			if (offset != 0) {
				for (int i = 0; i < entries.Length; i++) {
					if (entries[i].Offset == offset)
						return i;
				}
			}
			for (int i = 0; i < entries.Length; i++) {
				if (entries[i].Type == type)
					return i;
			}
			return -1;
		}

		static BundleInfo ReadBundleInfo(byte[] data, long headerOffset) {
			var info = new BundleInfo();
			using (var reader = new BinaryReader(new MemoryStream(data, writable: false), Encoding.UTF8, leaveOpen: true)) {
				reader.BaseStream.Position = headerOffset;
				info.MajorVersion = reader.ReadUInt32();
				info.MinorVersion = reader.ReadUInt32();
				int entryCount = reader.ReadInt32();
				info.BundleID = reader.ReadString();
				if (info.MajorVersion >= 2) {
					info.DepsJsonOffset = reader.ReadInt64();
					info.DepsJsonSize = reader.ReadInt64();
					info.RuntimeConfigJsonOffset = reader.ReadInt64();
					info.RuntimeConfigJsonSize = reader.ReadInt64();
					info.Flags = reader.ReadUInt64();
				}

				if (entryCount < 0)
					throw new InvalidDataException($"Invalid bundle entry count: {entryCount}");
				info.Entries = new EntryInfo[entryCount];
				for (int i = 0; i < entryCount; i++) {
					var entry = new EntryInfo();
					entry.Offset = reader.ReadInt64();
					entry.Size = reader.ReadInt64();
					if (info.MajorVersion >= 6)
						entry.CompressedSize = reader.ReadInt64();
					entry.Type = (BundleEntryType)reader.ReadByte();
					entry.RelativePath = reader.ReadString();
					info.Entries[i] = entry;
				}
			}
			return info;
		}

		static bool TryFindBundleHeader(byte[] data, out int signatureOffset, out long headerOffset) {
			signatureOffset = -1;
			headerOffset = 0;
			for (int i = data.Length - signatureSize; i >= headerOffsetSize; i--) {
				if (data[i] != bundleSignature[0])
					continue;

				bool match = true;
				for (int j = 1; j < signatureSize; j++) {
					if (data[i + j] != bundleSignature[j]) {
						match = false;
						break;
					}
				}
				if (!match)
					continue;

				long offset = ReadInt64LittleEndian(data, i - headerOffsetSize);
				if (offset <= i + signatureSize || offset >= data.Length)
					continue;
				if (!IsValidBundleHeader(data, offset))
					continue;

				signatureOffset = i;
				headerOffset = offset;
				return true;
			}
			return false;
		}

		static bool IsValidBundleHeader(byte[] data, long headerOffset) {
			if (headerOffset < 0 || headerOffset + 12 > data.Length)
				return false;
			uint majorVersion = ReadUInt32LittleEndian(data, (int)headerOffset);
			if (majorVersion < 2 || majorVersion > 6)
				return false;
			int entryCount = ReadInt32LittleEndian(data, (int)headerOffset + 8);
			return entryCount >= 0;
		}

		static uint ReadUInt32LittleEndian(byte[] data, int offset) =>
			(uint)data[offset] | ((uint)data[offset + 1] << 8) | ((uint)data[offset + 2] << 16) | ((uint)data[offset + 3] << 24);

		static int ReadInt32LittleEndian(byte[] data, int offset) => (int)ReadUInt32LittleEndian(data, offset);

		static long ReadInt64LittleEndian(byte[] data, int offset) {
			ulong value = 0;
			for (int i = 0; i < 8; i++)
				value |= (ulong)data[offset + i] << (8 * i);
			return (long)value;
		}

		static void WriteInt64LittleEndian(byte[] data, int offset, long value) {
			ulong v = (ulong)value;
			for (int i = 0; i < 8; i++)
				data[offset + i] = (byte)(v >> (8 * i));
		}

		static void WriteFileAtomically(string filename, byte[] data) {
			var fullPath = Path.GetFullPath(filename);
			var dir = Path.GetDirectoryName(fullPath);
			if (string.IsNullOrEmpty(dir))
				dir = Directory.GetCurrentDirectory();
			var tempPath = Path.Combine(dir, Path.GetFileName(fullPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");

			try {
				File.WriteAllBytes(tempPath, data);
				if (File.Exists(fullPath)) {
					try {
						File.Replace(tempPath, fullPath, null, ignoreMetadataErrors: true);
					}
					catch (PlatformNotSupportedException) {
						ReplaceFile(tempPath, fullPath);
					}
					catch (IOException) {
						ReplaceFile(tempPath, fullPath);
					}
				}
				else
					File.Move(tempPath, fullPath);
			}
			catch {
				try {
					if (File.Exists(tempPath))
						File.Delete(tempPath);
				}
				catch {
				}
				throw;
			}
		}

		static void ReplaceFile(string sourceFileName, string destFileName) {
			File.Copy(sourceFileName, destFileName, overwrite: true);
			File.Delete(sourceFileName);
		}
	}
}
