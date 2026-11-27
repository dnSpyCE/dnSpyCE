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
	[ExportDbgNativeFunctionHook(NtSetInformationThreadHook.NtdllDllName, NtSetInformationThreadHook.FuncName, new DbgArchitecture[0], new[] { DbgOperatingSystem.Windows })]
	sealed class NtSetInformationThreadHook : IDbgNativeFunctionHook {
		readonly DebuggerSettings debuggerSettings;

		public const string NtdllDllName = "ntdll.dll";
		public const string FuncName = "NtSetInformationThread";

		[ImportingConstructor]
		public NtSetInformationThreadHook(DebuggerSettings debuggerSettings) => this.debuggerSettings = debuggerSettings;

		public bool IsEnabled(DbgNativeFunctionHookContext context) => debuggerSettings.AntiNtSetInformationThread;

		public void Hook(DbgNativeFunctionHookContext context, out string? errorMessage) {
			switch (context.Process.Architecture) {
			case DbgArchitecture.X86:
				new NtSetInformationThreadPatcherX86(context).TryPatchX86(NtdllDllName, out errorMessage);
				break;

			case DbgArchitecture.X64:
				new NtSetInformationThreadPatcherX86(context).TryPatchX64(NtdllDllName, out errorMessage);
				break;

			default:
				Debug.Fail($"Unsupported architecture: {context.Process.Architecture}");
				errorMessage = $"Unsupported architecture: {context.Process.Architecture}";
				break;
			}
		}
	}

	sealed class NtSetInformationThreadPatcherX86 : PatcherX86 {
		const uint ThreadHideFromDebugger = 0x11;

		public NtSetInformationThreadPatcherX86(DbgNativeFunctionHookContext context) : base(context) { }

		public bool TryPatchX86(string dllName, [NotNullWhen(false)] out string? errorMessage) {
			var function = functionProvider.GetFunction(dllName, NtSetInformationThreadHook.FuncName);

			var c = new Assembler(process.Bitness);
			var original = c.CreateLabel();

			c.cmp(__dword_ptr[esp + 8], (int)ThreadHideFromDebugger);
			c.jne(original);
			c.xor(eax, eax);
			c.ret(16);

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

		public bool TryPatchX64(string dllName, [NotNullWhen(false)] out string? errorMessage) {
			var function = functionProvider.GetFunction(dllName, NtSetInformationThreadHook.FuncName);

			var c = new Assembler(process.Bitness);
			var original = c.CreateLabel();

			c.cmp(edx, (int)ThreadHideFromDebugger);
			c.jne(original);
			c.xor(eax, eax);
			c.ret();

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
