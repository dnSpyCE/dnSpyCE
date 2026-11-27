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
using System.Diagnostics;
using System.IO;
using System.Text;
using dnlib.IO;
using dnlib.PE;

namespace dnSpy.Debugger.DotNet.CorDebug.AntiAntiDebug {
	/// <summary>
	/// Finds the native implementation of a CoreCLR QCall. All QCalls are registered in a table of
	/// { name, function pointer } entries (see src/coreclr/vm/runtimehelpers.cpp, DllImportEntry()).
	/// The table isn't exported, so the name string is located in the CLR file and then the table
	/// entry that points to it. This works for any version as long as the CLR uses that table.
	/// </summary>
	sealed class QCallManager : IDisposable {
		/// <summary>
		/// true if we found the CLR module (coreclr.dll)
		/// </summary>
		public bool FoundClrModule { get; }

		readonly PEImage? peImage;
		readonly byte[]? fileData;
		readonly ulong clrDllBaseAddress;
		readonly ulong imageBase;
		readonly int ptrSize;
		readonly uint textRva;
		readonly uint textEndRva;

		public QCallManager(int pid, string clrFilename) {
			if (clrFilename is null)
				throw new ArgumentNullException(nameof(clrFilename));

			ulong baseAddress = 0;
			using (var process = Process.GetProcessById(pid)) {
				foreach (ProcessModule? module in process.Modules) {
					if (module is not null && StringComparer.OrdinalIgnoreCase.Equals(clrFilename, module.FileName)) {
						baseAddress = (ulong)module.BaseAddress.ToInt64();
						break;
					}
				}
			}
			if (baseAddress == 0)
				return;

			FoundClrModule = true;
			clrDllBaseAddress = baseAddress;
			try {
				fileData = File.ReadAllBytes(clrFilename);
				peImage = new PEImage(fileData, clrFilename);
				imageBase = peImage.ImageNTHeaders.OptionalHeader.ImageBase;
				ptrSize = peImage.ImageNTHeaders.OptionalHeader.Magic == 0x010B ? 4 : 8;
				foreach (var sect in peImage.ImageSectionHeaders) {
					if (sect.DisplayName == ".text") {
						textRva = (uint)sect.VirtualAddress;
						textEndRva = textRva + sect.VirtualSize;
						break;
					}
				}
			}
			catch {
				peImage = null;
				fileData = null;
			}
		}

		/// <summary>
		/// Finds the address of a QCall entry point in the debuggee, eg.
		/// "DebugDebugger_IsManagedDebuggerAttached"
		/// </summary>
		public bool TryGetFuncAddress(string entryPointName, out ulong address) {
			address = 0;
			if (!FoundClrModule || fileData is null || peImage is null)
				return false;

			var nameBytes = Encoding.ASCII.GetBytes(entryPointName);
			for (int nameOffset = 0; nameOffset <= fileData.Length - nameBytes.Length; nameOffset++) {
				if (!Matches(nameOffset, nameBytes))
					continue;
				// Must be the start of the string and not a part of a longer name
				if (nameOffset > 0 && fileData[nameOffset - 1] != 0)
					continue;
				uint nameRva;
				try {
					nameRva = (uint)peImage.ToRVA((FileOffset)(long)nameOffset);
				}
				catch {
					continue;
				}
				if (!TryGetTableEntryImageRva(nameRva, out uint funcRva))
					continue;
				if (textRva <= funcRva && funcRva < textEndRva) {
					address = clrDllBaseAddress + funcRva;
					return true;
				}
			}
			return false;
		}

		/// <summary>
		/// Finds the table entry whose name pointer references <paramref name="nameRva"/> and returns
		/// the RVA of its function pointer. The function pointer of a table entry is stored right
		/// after the name pointer.
		/// </summary>
		bool TryGetTableEntryImageRva(uint nameRva, out uint funcRva) {
			funcRva = 0;
			var nameVa = imageBase + nameRva;
			var namePtrBytes = ptrSize == 8 ? BitConverter.GetBytes(nameVa) : BitConverter.GetBytes((uint)nameVa);
			for (int offset = 0; offset <= fileData!.Length - ptrSize * 2; offset += ptrSize) {
				if (!Matches(offset, namePtrBytes))
					continue;
				var fnVa = ReadPointer(offset + ptrSize);
				if (fnVa < imageBase)
					continue;
				var rva = fnVa - imageBase;
				if (rva > uint.MaxValue)
					continue;
				funcRva = (uint)rva;
				return true;
			}
			return false;
		}

		ulong ReadPointer(int offset) {
			if (ptrSize == 4)
				return BitConverter.ToUInt32(fileData!, offset);
			return BitConverter.ToUInt64(fileData!, offset);
		}

		bool Matches(int offset, byte[] value) {
			if (offset < 0 || offset > fileData!.Length - value.Length)
				return false;
			for (int i = 0; i < value.Length; i++) {
				if (fileData[offset + i] != value[i])
					return false;
			}
			return true;
		}

		public void Dispose() => peImage?.Dispose();
	}
}
