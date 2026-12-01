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

using System.ComponentModel.Composition;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using dnSpy.Contracts.Debugger;
using dnSpy.Contracts.Debugger.AntiAntiDebug;
using Iced.Intel;
using static Iced.Intel.AssemblerRegisters;

namespace dnSpy.Debugger.AntiAntiDebug {
	[ExportDbgNativeFunctionHook(NtQueryInformationProcessHook.NtdllDllName, NtQueryInformationProcessHook.FuncName, new DbgArchitecture[0], new[] { DbgOperatingSystem.Windows })]
	sealed class NtQueryInformationProcessHook : IDbgNativeFunctionHook {
		readonly DebuggerSettings debuggerSettings;

		public const string NtdllDllName = "ntdll.dll";
		public const string FuncName = "NtQueryInformationProcess";

		[ImportingConstructor]
		public NtQueryInformationProcessHook(DebuggerSettings debuggerSettings) => this.debuggerSettings = debuggerSettings;

		// NOTE: AntiPebFlags is intentionally NOT handled here. PEB flags are cleared directly in
		// memory by PreventPebDetection, which doesn't require patching ntdll. Patching
		// NtQueryInformationProcess for the PEB case is redundant and any problem in the generated
		// trampoline crashes the debuggee while it's starting, which leaves all breakpoints unbound
		// ("the breakpoint will not currently be hit").
		public bool IsEnabled(DbgNativeFunctionHookContext context) =>
			debuggerSettings.AntiNtQueryInformationProcess || debuggerSettings.AntiParentProcessCheck;

		public void Hook(DbgNativeFunctionHookContext context, out string? errorMessage) {
			bool antiDebug = debuggerSettings.AntiNtQueryInformationProcess;
			bool spoofParent = debuggerSettings.AntiParentProcessCheck;
			// PEB flags are cleared by PreventPebDetection, never by this hook
			bool antiPeb = false;
			int explorerPid = spoofParent ? GetExplorerProcessId() : 0;
			if (spoofParent && explorerPid == 0)
				spoofParent = false;

			switch (context.Process.Architecture) {
			case DbgArchitecture.X86:
				new NtQueryInformationProcessPatcherX86(context).TryPatchX86(NtdllDllName, antiDebug, spoofParent, antiPeb, explorerPid, out errorMessage);
				break;

			case DbgArchitecture.X64:
				new NtQueryInformationProcessPatcherX86(context).TryPatchX64(NtdllDllName, antiDebug, spoofParent, antiPeb, explorerPid, out errorMessage);
				break;

			default:
				Debug.Fail($"Unsupported architecture: {context.Process.Architecture}");
				errorMessage = $"Unsupported architecture: {context.Process.Architecture}";
				break;
			}
		}

		static int GetExplorerProcessId() {
			try {
				var processes = System.Diagnostics.Process.GetProcessesByName("explorer");
				return processes.Length == 0 ? 0 : processes[0].Id;
			}
			catch {
				return 0;
			}
		}
	}

	sealed class NtQueryInformationProcessPatcherX86 : PatcherX86 {
		const uint ProcessBasicInformation = 0;
		const uint ProcessDebugPort = 7;
		const uint ProcessDebugObjectHandle = 0x1E;
		const uint ProcessDebugFlags = 0x1F;
		const uint STATUS_PORT_NOT_SET = 0xC0000353;
		const int PROCESS_BASIC_INFORMATION_SIZE_X86 = 0x18;
		const int PROCESS_BASIC_INFORMATION_SIZE_X64 = 0x30;
		const int PEB_BASE_OFFSET_X86 = 0x04;
		const int PEB_BASE_OFFSET_X64 = 0x08;
		const int PEB_BEING_DEBUGGED_OFFSET = 0x02;
		const int PEB_NTGLOBALFLAG_OFFSET_X86 = 0x68;
		const int PEB_NTGLOBALFLAG_OFFSET_X64 = 0xBC;
		const int NTGLOBALFLAG_DEBUG_MASK = unchecked((int)0xFFFFFF8F);
		const int UNIQUE_PID_OFFSET_X86 = 0x10;
		const int UNIQUE_PID_OFFSET_X64 = 0x20;
		const int INHERITED_PID_OFFSET_X86 = 0x14;
		const int INHERITED_PID_OFFSET_X64 = 0x28;

		public NtQueryInformationProcessPatcherX86(DbgNativeFunctionHookContext context) : base(context) { }

		public bool TryPatchX86(string dllName, bool antiDebug, bool spoofParent, bool antiPeb, int explorerPid, [NotNullWhen(false)] out string? errorMessage) {
			var function = functionProvider.GetFunction(dllName, NtQueryInformationProcessHook.FuncName);

			var c = new Assembler(process.Bitness);
			var original = c.CreateLabel();
			var class0 = c.CreateLabel();
			var skipPeb = c.CreateLabel();
			var grandpa = c.CreateLabel();
			var done0 = c.CreateLabel();
			var port = c.CreateLabel();
			var obj = c.CreateLabel();
			var flags = c.CreateLabel();
			var ret0 = c.CreateLabel();
			var objRet = c.CreateLabel();
			var flagsRet = c.CreateLabel();

			c.mov(eax, __dword_ptr[esp + 8]);

			if (spoofParent || antiPeb) {
				c.test(eax, eax);
				c.je(class0);
			}

			if (antiDebug) {
				c.cmp(eax, (int)ProcessDebugPort);
				c.je(port);
				c.cmp(eax, (int)ProcessDebugObjectHandle);
				c.je(obj);
				c.cmp(eax, (int)ProcessDebugFlags);
				c.je(flags);
			}

			c.jmp(original);

			if (antiDebug) {
				c.Label(ref port);
				c.cmp(__dword_ptr[esp + 16], 4);
				c.jb(ret0);
				c.mov(ecx, __dword_ptr[esp + 12]);
				c.test(ecx, ecx);
				c.je(ret0);
				c.mov(__dword_ptr[ecx], 0);
				c.Label(ref ret0);
				c.xor(eax, eax);
				c.ret(20);

				c.Label(ref obj);
				c.cmp(__dword_ptr[esp + 16], 4);
				c.jb(objRet);
				c.mov(ecx, __dword_ptr[esp + 12]);
				c.test(ecx, ecx);
				c.je(objRet);
				c.mov(__dword_ptr[ecx], 0);
				c.Label(ref objRet);
				c.mov(eax, STATUS_PORT_NOT_SET);
				c.ret(20);

				c.Label(ref flags);
				c.cmp(__dword_ptr[esp + 16], 4);
				c.jb(flagsRet);
				c.mov(ecx, __dword_ptr[esp + 12]);
				c.test(ecx, ecx);
				c.je(flagsRet);
				c.mov(__dword_ptr[ecx], 1);
				c.Label(ref flagsRet);
				c.xor(eax, eax);
				c.ret(20);
			}

			if (spoofParent || antiPeb) {
				c.Label(ref class0);
				c.push(ebp);
				c.mov(ebp, esp);
				c.sub(esp, 16);
				c.mov(eax, __dword_ptr[ebp + 16]);
				c.mov(__dword_ptr[ebp - 4], eax);
				c.push(__dword_ptr[ebp + 24]);
				c.push(__dword_ptr[ebp + 20]);
				c.push(__dword_ptr[ebp + 16]);
				c.push(__dword_ptr[ebp + 12]);
				c.push(__dword_ptr[ebp + 8]);
				c.mov(eax, (uint)function.NewFunctionAddress);
				c.call(eax);
				c.mov(__dword_ptr[ebp - 8], eax);
				c.test(eax, eax);
				c.js(done0);
				c.mov(ecx, __dword_ptr[ebp - 4]);
				c.test(ecx, ecx);
				c.je(done0);
				c.cmp(__dword_ptr[ebp + 20], PROCESS_BASIC_INFORMATION_SIZE_X86);
				c.jb(done0);

				if (antiPeb) {
					c.mov(edx, __dword_ptr[ecx + PEB_BASE_OFFSET_X86]);
					c.test(edx, edx);
					// When spoofParent is disabled, the skipPeb target is the same instruction
					// as done0, and Iced only allows one label per instruction
					c.je(spoofParent ? skipPeb : done0);
					c.mov(__byte_ptr[edx + PEB_BEING_DEBUGGED_OFFSET], 0);
					c.and(__dword_ptr[edx + PEB_NTGLOBALFLAG_OFFSET_X86], NTGLOBALFLAG_DEBUG_MASK);
					if (spoofParent)
						c.Label(ref skipPeb);
				}

				if (spoofParent) {
					c.mov(eax, __dword_ptr[ecx + UNIQUE_PID_OFFSET_X86]);
					c.cmp(eax, explorerPid);
					c.je(grandpa);
					c.mov(__dword_ptr[ecx + INHERITED_PID_OFFSET_X86], explorerPid);
					c.jmp(done0);
					c.Label(ref grandpa);
					c.mov(__dword_ptr[ecx + INHERITED_PID_OFFSET_X86], 0);
				}

				c.Label(ref done0);
				c.mov(eax, __dword_ptr[ebp - 8]);
				c.leave();
				c.ret(20);
			}

			c.Label(ref original);
			c.mov(eax, (uint)function.NewFunctionAddress);
			c.jmp(eax);

			if (!c.TryAssemble(new CodeWriterImpl(function), function.NewCodeAddress, out var encErrMsg, out _)) {
				errorMessage = $"Failed to encode: {encErrMsg}";
				return false;
			}
			errorMessage = null;
			return true;
		}

		public bool TryPatchX64(string dllName, bool antiDebug, bool spoofParent, bool antiPeb, int explorerPid, [NotNullWhen(false)] out string? errorMessage) {
			var function = functionProvider.GetFunction(dllName, NtQueryInformationProcessHook.FuncName);

			var c = new Assembler(process.Bitness);
			var original = c.CreateLabel();
			var class0 = c.CreateLabel();
			var skipPeb = c.CreateLabel();
			var grandpa = c.CreateLabel();
			var done0 = c.CreateLabel();
			var port = c.CreateLabel();
			var obj = c.CreateLabel();
			var flags = c.CreateLabel();
			var ret0 = c.CreateLabel();
			var objRet = c.CreateLabel();
			var flagsRet = c.CreateLabel();

			if (spoofParent || antiPeb) {
				c.cmp(edx, (int)ProcessBasicInformation);
				c.je(class0);
			}

			if (antiDebug) {
				c.cmp(edx, (int)ProcessDebugPort);
				c.je(port);
				c.cmp(edx, (int)ProcessDebugObjectHandle);
				c.je(obj);
				c.cmp(edx, (int)ProcessDebugFlags);
				c.je(flags);
			}

			c.jmp(original);

			if (antiDebug) {
				c.Label(ref port);
				c.cmp(r9d, 8);
				c.jb(ret0);
				c.test(r8, r8);
				c.je(ret0);
				c.mov(__qword_ptr[r8], 0);
				c.Label(ref ret0);
				c.xor(eax, eax);
				c.ret();

				c.Label(ref obj);
				c.cmp(r9d, 8);
				c.jb(objRet);
				c.test(r8, r8);
				c.je(objRet);
				c.mov(__qword_ptr[r8], 0);
				c.Label(ref objRet);
				c.mov(eax, STATUS_PORT_NOT_SET);
				c.ret();

				c.Label(ref flags);
				c.cmp(r9d, 4);
				c.jb(flagsRet);
				c.test(r8, r8);
				c.je(flagsRet);
				c.mov(__dword_ptr[r8], 1);
				c.Label(ref flagsRet);
				c.xor(eax, eax);
				c.ret();
			}

			if (spoofParent || antiPeb) {
				c.Label(ref class0);
				c.push(rbp);
				c.mov(rbp, rsp);
				c.sub(rsp, 64);
				c.mov(__qword_ptr[rbp - 8], r8);
				c.mov(__qword_ptr[rbp - 16], rcx);
				c.mov(__qword_ptr[rbp - 24], r9);
				c.sub(rsp, 0x20);
				// The 5th arg is at [rbp+0x30] (entry [rsp+0x28], +8 for the pushed rbp)
				c.mov(rax, __qword_ptr[rbp + 0x30]);
				c.mov(__qword_ptr[rsp + 0x20], rax);
				c.mov(rcx, __qword_ptr[rbp - 16]);
				c.xor(edx, edx);
				c.mov(r8, __qword_ptr[rbp - 8]);
				c.mov(r9, __qword_ptr[rbp - 24]);
				c.mov(r10, function.NewFunctionAddress);
				c.call(r10);
				c.add(rsp, 0x20);
				c.mov(__dword_ptr[rbp - 32], eax);
				c.test(eax, eax);
				c.js(done0);
				c.mov(rcx, __qword_ptr[rbp - 8]);
				c.test(rcx, rcx);
				c.je(done0);
				c.mov(rax, __qword_ptr[rbp - 24]);
				c.cmp(rax, PROCESS_BASIC_INFORMATION_SIZE_X64);
				c.jb(done0);

				if (antiPeb) {
					c.mov(rdx, __qword_ptr[rcx + PEB_BASE_OFFSET_X64]);
					c.test(rdx, rdx);
					// When spoofParent is disabled, the skipPeb target is the same instruction
					// as done0, and Iced only allows one label per instruction
					c.je(spoofParent ? skipPeb : done0);
					c.mov(__byte_ptr[rdx + PEB_BEING_DEBUGGED_OFFSET], 0);
					c.and(__dword_ptr[rdx + PEB_NTGLOBALFLAG_OFFSET_X64], NTGLOBALFLAG_DEBUG_MASK);
					if (spoofParent)
						c.Label(ref skipPeb);
				}

				if (spoofParent) {
					c.mov(rax, __qword_ptr[rcx + UNIQUE_PID_OFFSET_X64]);
					c.cmp(rax, explorerPid);
					c.je(grandpa);
					c.mov(__dword_ptr[rcx + INHERITED_PID_OFFSET_X64], explorerPid);
					c.jmp(done0);
					c.Label(ref grandpa);
					c.mov(__dword_ptr[rcx + INHERITED_PID_OFFSET_X64], 0);
				}

				c.Label(ref done0);
				c.mov(eax, __dword_ptr[rbp - 32]);
				c.leave();
				c.ret();
			}

			c.Label(ref original);
			c.mov(r10, function.NewFunctionAddress);
			c.jmp(r10);

			if (!c.TryAssemble(new CodeWriterImpl(function), function.NewCodeAddress, out var encErrMsg, out _)) {
				errorMessage = $"Failed to encode: {encErrMsg}";
				return false;
			}
			errorMessage = null;
			return true;
		}
	}
}
