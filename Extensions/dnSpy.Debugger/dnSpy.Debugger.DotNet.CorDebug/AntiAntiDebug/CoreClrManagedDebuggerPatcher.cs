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
using System.Diagnostics.CodeAnalysis;
using dnSpy.Contracts.Debugger;

namespace dnSpy.Debugger.DotNet.CorDebug.AntiAntiDebug {
	/// <summary>
	/// Patches the CoreCLR functions used by the System.Diagnostics.Debugger class. The managed
	/// properties/methods (Debugger.IsAttached, Debugger.IsLogging()) are inlined by the JIT and the
	/// QCalls use SuppressGCTransition, so the JIT calls the native functions directly and patching
	/// the managed side has no effect. This is the .NET Core equivalent of the ECall patches used
	/// for .NET Framework.
	/// </summary>
	static class CoreClrManagedDebuggerPatcher {
		// xor eax,eax / retn
		static readonly byte[] returnZero = new byte[] { 0x33, 0xC0, 0xC3 };

		public static bool TryPatch(DbgProcess process, string clrFilename, [NotNullWhen(false)] out string? errorMessage) {
			// .NET 10+ registers the methods as QCalls, .NET 9 and earlier as ECalls/FCalls
			using (var mgr = new QCallManager(process.Id, clrFilename)) {
				if (!mgr.FoundClrModule) {
					errorMessage = $"Couldn't find the CLR dll file: {clrFilename}";
					return false;
				}
				bool patched = Patch(mgr, process, "DebugDebugger_IsManagedDebuggerAttached");
				patched |= Patch(mgr, process, "DebugDebugger_IsLoggingHelper");
				if (patched) {
					errorMessage = null;
					return true;
				}
			}

			var ecallMgr = new ECallManager(process.Id, clrFilename);
			if (!ecallMgr.FoundClrModule) {
				errorMessage = $"Couldn't find the CLR dll file: {clrFilename}";
				return false;
			}
			Patch(ecallMgr, process, "get_IsAttached");
			Patch(ecallMgr, process, "IsDebuggerAttached");
			Patch(ecallMgr, process, "IsLogging");

			errorMessage = null;
			return true;
		}

		static bool Patch(QCallManager mgr, DbgProcess process, string entryPointName) {
			if (!mgr.TryGetFuncAddress(entryPointName, out ulong address))
				return false;
			process.WriteMemory(address, returnZero);
			return true;
		}

		static void Patch(ECallManager mgr, DbgProcess process, string methodName) {
			if (mgr.FindFunc("System.Diagnostics.Debugger", methodName, out ulong address) && address != 0)
				process.WriteMemory(address, returnZero);
		}
	}
}
