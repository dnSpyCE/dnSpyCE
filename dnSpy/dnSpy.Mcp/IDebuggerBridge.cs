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

namespace dnSpy.Mcp {
	/// <summary>
	/// Debugger bridge implemented by the dnSpyCE extension. String based so the core library
	/// doesn't reference any debugger contracts.
	/// </summary>
	public interface IDebuggerBridge {
		string Start(string filename, string? arguments, bool breakAtEntry);
		string State();
		void Break();
		void Continue();
		void Stop();
		string ListThreads();
		string GetCallStack(int maxFrames);
		string SetBreakpoint(string moduleNameOrPath, uint token, uint offset, string? condition);
		string ListBreakpoints();
		void RemoveBreakpoint(int id);
		string GetLocals(int maxItems);
		string Evaluate(string expression);
		string ReadMemory(ulong address, int size);
		void WriteMemory(ulong address, byte[] bytes);
	}
}
