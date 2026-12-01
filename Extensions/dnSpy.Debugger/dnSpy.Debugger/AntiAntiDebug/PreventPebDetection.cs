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
using System.ComponentModel.Composition;
using System.Runtime.InteropServices;
using dnSpy.Contracts.Debugger;

namespace dnSpy.Debugger.AntiAntiDebug {
	/// <summary>
	/// Clears the PEB debug flags (BeingDebugged, NtGlobalFlag and the debug heap flags) as soon as
	/// the debugger has connected to the process. Unlike the NtQueryInformationProcess() hook this
	/// doesn't depend on the target calling any API, so it also stops code that reads the PEB
	/// directly and code that uses direct syscalls (syscall / int 2E) to read the PEB.
	/// </summary>
	[Export(typeof(IDbgManagerStartListener))]
	sealed class PreventPebDetection : IDbgManagerStartListener {
		readonly DebuggerSettings debuggerSettings;

		[ImportingConstructor]
		PreventPebDetection(DebuggerSettings debuggerSettings) => this.debuggerSettings = debuggerSettings;

		void IDbgManagerStartListener.OnStart(DbgManager dbgManager) =>
			dbgManager.MessageProcessCreated += DbgManager_MessageProcessCreated;

		void DbgManager_MessageProcessCreated(object? sender, DbgMessageProcessCreatedEventArgs e) {
			if (!debuggerSettings.AntiPebFlags)
				return;
			var process = e.Process;
			if (process.OperatingSystem != DbgOperatingSystem.Windows)
				return;

			// Don't touch the process memory from MessageProcessCreated. At this point the engine
			// is still starting the process and doing (slow) ReadMemory/WriteMemory on the debug
			// message thread prevents the later module-load / breakpoint-binding events from
			// being processed, so every breakpoint stays unbound ("will not currently be hit").
			// Wait until the process has really stopped for the first time.
			if (process.IsRunning) {
				EventHandler? handler = null;
				handler = (s, e2) => {
					if (process.IsRunning)
						return;
					process.IsRunningChanged -= handler;
					ClearPebFlags(process);
				};
				process.IsRunningChanged += handler;
			}
			else
				ClearPebFlags(process);
		}

		void ClearPebFlags(DbgProcess process) {
			try {
				if (!PebDebugFlags.Clear(process))
					process.DbgManager.WriteMessage($"Couldn't clear PEB debug flags (pid={process.Id})");
			}
			catch (Exception ex) {
				process.DbgManager.WriteMessage($"Couldn't clear PEB debug flags (pid={process.Id}): {ex.Message}");
			}
		}
	}

	static class PebDebugFlags {
		const int PEB_BEING_DEBUGGED_OFFSET = 0x02;
		const int PEB_PROCESS_HEAP_OFFSET_X86 = 0x18;
		const int PEB_PROCESS_HEAP_OFFSET_X64 = 0x30;
		const int PEB_NTGLOBALFLAG_OFFSET_X86 = 0x68;
		const int PEB_NTGLOBALFLAG_OFFSET_X64 = 0xBC;
		// PEB.NumberOfHeaps / PEB.MaximumNumberOfHeaps / PEB.ProcessHeaps (verified against Win11 x64 and x86)
		const int PEB_NUMBEROFHEAPS_OFFSET_X86 = 0x88;
		const int PEB_NUMBEROFHEAPS_OFFSET_X64 = 0xE8;
		const int PEB_MAXNUMBEROFHEAPS_OFFSET_X86 = 0x8C;
		const int PEB_MAXNUMBEROFHEAPS_OFFSET_X64 = 0xEC;
		const int PEB_PROCESSHEAPS_OFFSET_X86 = 0x90;
		const int PEB_PROCESSHEAPS_OFFSET_X64 = 0xF0;
		const uint NTGLOBALFLAG_DEBUG_BITS = 0x00000070;// FLG_HEAP_ENABLE_TAIL_CHECK | FLG_HEAP_ENABLE_FREE_CHECK | FLG_HEAP_VALIDATE_PARAMETERS
		const uint NTGLOBALFLAG_VALID_BITS = 0x0000FFFF;// NtGlobalFlag only uses the lower 16 bits
		const int HEAP_FLAGS_OFFSET_X86 = 0x40;
		const int HEAP_FORCEFLAGS_OFFSET_X86 = 0x44;
		const int HEAP_FLAGS_OFFSET_X64 = 0x70;
		const int HEAP_FORCEFLAGS_OFFSET_X64 = 0x74;
		const uint HEAP_DEBUG_BITS = 0x60000060;// HEAP_VALIDATE_ALL_ENABLED | HEAP_VALIDATE_PARAMETERS_ENABLED | HEAP_FREE_CHECKING_ENABLED | HEAP_TAIL_CHECKING_ENABLED
		const uint MAX_HEAPS = 0x100;
		const ulong USER_MAX_ADDRESS = 0x7FFF_FFFF_0000;

		const uint ProcessBasicInformation = 0;
		const uint ProcessWow64Information = 26;

		[DllImport("ntdll.dll")]
		static extern int NtQueryInformationProcess(IntPtr ProcessHandle, uint ProcessInformationClass, out PROCESS_BASIC_INFORMATION ProcessInformation, int ProcessInformationLength, out int ReturnLength);

		[DllImport("ntdll.dll", EntryPoint = "NtQueryInformationProcess")]
		static extern int NtQueryInformationProcessWow64(IntPtr ProcessHandle, uint ProcessInformationClass, out IntPtr ProcessInformation, int ProcessInformationLength, out int ReturnLength);

		[StructLayout(LayoutKind.Sequential)]
		struct PROCESS_BASIC_INFORMATION {
			public IntPtr ExitStatus;
			public IntPtr PebBaseAddress;
			public IntPtr AffinityMask;
			public IntPtr BasePriority;
			public IntPtr UniqueProcessId;
			public IntPtr InheritedFromUniqueProcessId;
		}

		public static bool Clear(DbgProcess process) {
			int bitness = process.Bitness;
			if (bitness != 32 && bitness != 64)
				return false;

			// PROCESS_QUERY_INFORMATION is needed by NtQueryInformationProcess(ProcessBasicInformation),
			// dnSpy's own process handle only has PROCESS_QUERY_LIMITED_INFORMATION
			var hProcess = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_INFORMATION, false, (uint)process.Id);
			if (hProcess == IntPtr.Zero)
				return false;

			try {
				bool cleared = false;
				if (bitness == 64) {
					ulong peb = GetPeb(hProcess);
					if (peb == 0)
						return false;
					cleared = ClearPeb(process, peb, is32: false);
				}
				else if (Environment.Is64BitProcess) {
					// WOW64: ProcessBasicInformation returns the 64-bit PEB, the 32-bit PEB is
					// returned by ProcessWow64Information.
					ulong peb32 = GetWow64Peb(hProcess);
					if (peb32 != 0)
						cleared |= ClearPeb(process, peb32, is32: true);
					ulong peb64 = GetPeb(hProcess);
					if (peb64 != 0)
						cleared |= ClearPeb(process, peb64, is32: false);
				}
				else {
					ulong peb = GetPeb(hProcess);
					if (peb == 0)
						return false;
					cleared = ClearPeb(process, peb, is32: true);
				}
				return cleared;
			}
			finally {
				NativeMethods.CloseHandle(hProcess);
			}
		}

		static ulong GetPeb(IntPtr hProcess) {
			if (NtQueryInformationProcess(hProcess, ProcessBasicInformation, out var info, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _) < 0)
				return 0;
			return (ulong)info.PebBaseAddress.ToInt64();
		}

		static ulong GetWow64Peb(IntPtr hProcess) {
			if (NtQueryInformationProcessWow64(hProcess, ProcessWow64Information, out var peb, IntPtr.Size, out _) < 0)
				return 0;
			return (uint)peb.ToInt64();
		}

		static bool ClearPeb(DbgProcess process, ulong peb, bool is32) {
			if (peb < 0x10000)
				return false;

			// PEB.BeingDebugged
			process.WriteMemory(peb + PEB_BEING_DEBUGGED_OFFSET, new byte[1]);

			// PEB.NtGlobalFlag: clear the heap debug flags. Must be done before the (default) heap
			// is created so that ntdll creates a normal heap.
			int ntGlobalFlagOffset = is32 ? PEB_NTGLOBALFLAG_OFFSET_X86 : PEB_NTGLOBALFLAG_OFFSET_X64;
			if (TryReadU32(process, peb + (ulong)ntGlobalFlagOffset, out uint ntGlobalFlag)) {
				// Only write if the value looks like a global flags value. If the PEB layout changed
				// (other Windows version) a wrong offset must not corrupt unrelated memory.
				if ((ntGlobalFlag & ~NTGLOBALFLAG_VALID_BITS) == 0 && (ntGlobalFlag & NTGLOBALFLAG_DEBUG_BITS) != 0)
					process.WriteMemory(peb + (ulong)ntGlobalFlagOffset, BitConverter.GetBytes(ntGlobalFlag & ~NTGLOBALFLAG_DEBUG_BITS));
			}

			// PEB.ProcessHeap: clear the debug flags of the default heap (needed when attaching
			// to a process that was created before the debugger was attached).
			// NOTE: Don't walk every heap (PEB.ProcessHeaps) and patch heap headers. That runs
			// while the process is still initializing and a wrong heap layout / offset corrupts
			// the heap, which crashes the debuggee and makes every breakpoint unbound
			// ("the breakpoint will not currently be hit").
			int processHeapOffset = is32 ? PEB_PROCESS_HEAP_OFFSET_X86 : PEB_PROCESS_HEAP_OFFSET_X64;
			if (TryReadPointer(process, peb + (ulong)processHeapOffset, is32, out ulong heap))
				ClearHeapFlags(process, heap, is32);

			return true;
		}

		static void ClearAllHeaps(DbgProcess process, ulong peb, bool is32) {
			int numberOfHeapsOffset = is32 ? PEB_NUMBEROFHEAPS_OFFSET_X86 : PEB_NUMBEROFHEAPS_OFFSET_X64;
			int maxNumberOfHeapsOffset = is32 ? PEB_MAXNUMBEROFHEAPS_OFFSET_X86 : PEB_MAXNUMBEROFHEAPS_OFFSET_X64;
			int processHeapsOffset = is32 ? PEB_PROCESSHEAPS_OFFSET_X86 : PEB_PROCESSHEAPS_OFFSET_X64;
			if (!TryReadU32(process, peb + (ulong)numberOfHeapsOffset, out uint numberOfHeaps) ||
				!TryReadU32(process, peb + (ulong)maxNumberOfHeapsOffset, out uint maxNumberOfHeaps) ||
				!TryReadPointer(process, peb + (ulong)processHeapsOffset, is32, out ulong processHeaps))
				return;
			// Validate the values so a wrong PEB offset (other Windows version) can't make us
			// touch random memory. Each heap pointer gets validated again in ClearHeapFlags().
			if (numberOfHeaps == 0 || numberOfHeaps > MAX_HEAPS || maxNumberOfHeaps < numberOfHeaps || maxNumberOfHeaps > MAX_HEAPS * 4)
				return;
			if (!IsValidAddress(processHeaps, is32))
				return;

			int ptrSize = is32 ? 4 : 8;
			for (uint i = 0; i < numberOfHeaps; i++) {
				if (TryReadPointer(process, processHeaps + (ulong)i * (ulong)ptrSize, is32, out ulong heap))
					ClearHeapFlags(process, heap, is32);
			}
		}

		static void ClearHeapFlags(DbgProcess process, ulong heap, bool is32) {
			// Heaps are always in user space and 64KB aligned
			if (!IsValidAddress(heap, is32) || (heap & 0xFFFF) != 0)
				return;
			int heapFlagsOffset = is32 ? HEAP_FLAGS_OFFSET_X86 : HEAP_FLAGS_OFFSET_X64;
			int heapForceFlagsOffset = is32 ? HEAP_FORCEFLAGS_OFFSET_X86 : HEAP_FORCEFLAGS_OFFSET_X64;
			ClearBits(process, heap + (ulong)heapFlagsOffset, HEAP_DEBUG_BITS);
			ClearBits(process, heap + (ulong)heapForceFlagsOffset, HEAP_DEBUG_BITS);
		}

		static bool IsValidAddress(ulong address, bool is32) =>
			address >= 0x10000 && address < USER_MAX_ADDRESS && (!is32 || address <= uint.MaxValue);

		static bool TryReadU32(DbgProcess process, ulong address, out uint value) {
			value = 0;
			var buf = process.ReadMemory(address, 4);
			if (buf.Length != 4)
				return false;
			value = BitConverter.ToUInt32(buf, 0);
			return true;
		}

		static bool TryReadPointer(DbgProcess process, ulong address, bool is32, out ulong value) {
			value = 0;
			var buf = process.ReadMemory(address, is32 ? 4 : 8);
			if (is32) {
				if (buf.Length != 4)
					return false;
				value = BitConverter.ToUInt32(buf, 0);
			}
			else {
				if (buf.Length != 8)
					return false;
				value = BitConverter.ToUInt64(buf, 0);
			}
			return true;
		}

		static void ClearBits(DbgProcess process, ulong address, uint mask) {
			if (!TryReadU32(process, address, out uint value))
				return;
			// Don't write anything if the debug bits aren't set (also keeps a wrong offset harmless)
			if ((value & mask) == 0)
				return;
			process.WriteMemory(address, BitConverter.GetBytes(value & ~mask));
		}
	}
}
