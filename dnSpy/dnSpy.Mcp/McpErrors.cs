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

namespace dnSpy.Mcp {
	/// <summary>
	/// Machine readable error codes returned in <c>structuredContent.code</c>.
	/// </summary>
	public static class McpErrorCode {
		public const string ToolError = "TOOL_ERROR";
		public const string WriteDisabled = "WRITE_DISABLED";
		public const string InvalidArgument = "INVALID_ARGUMENT";
		public const string NotFound = "NOT_FOUND";
		public const string Ambiguous = "AMBIGUOUS";
		public const string NotGui = "NOT_GUI";
		public const string Unsupported = "UNSUPPORTED";
		public const string DebuggerUnavailable = "DEBUGGER_UNAVAILABLE";
		public const string NotDebugging = "NOT_DEBUGGING";
		public const string IoError = "IO_ERROR";
		public const string UndoFailed = "UNDO_FAILED";
		public const string Internal = "INTERNAL";
	}

	/// <summary>
	/// Thrown by tool implementations to abort with a specific error code.
	/// </summary>
	public sealed class McpToolException : Exception {
		public string Code { get; }

		public McpToolException(string code, string message) : base(message) {
			Code = string.IsNullOrEmpty(code) ? McpErrorCode.ToolError : code;
		}

		public McpToolException(string code, string message, Exception innerException) : base(message, innerException) {
			Code = string.IsNullOrEmpty(code) ? McpErrorCode.ToolError : code;
		}
	}
}
