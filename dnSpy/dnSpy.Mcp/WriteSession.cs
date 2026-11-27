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

namespace dnSpy.Mcp {
	public sealed class WriteAuditEntry {
		public int Id { get; }
		public DateTime TimeUtc { get; }
		public string Tool { get; }
		public string Assembly { get; }
		public string Summary { get; }
		/// <summary>False once the entry was evicted from the audit list (too old to undo).</summary>
		public bool CanUndo { get; internal set; }
		internal Action? Undo { get; set; }

		internal WriteAuditEntry(int id, string tool, string assembly, string summary, Action? undo) {
			Id = id;
			TimeUtc = DateTime.UtcNow;
			Tool = tool;
			Assembly = assembly;
			Summary = summary;
			Undo = undo;
			CanUndo = undo is not null;
		}
	}

	/// <summary>
	/// Write mode switch, concurrency lock, audit trail and single-step undo.
	/// Writes are disabled until <see cref="SetEnabled"/> is called with true.
	/// </summary>
	public sealed class WriteSession {
		readonly object syncRoot = new object();
		readonly List<WriteAuditEntry> audit = new List<WriteAuditEntry>();
		int nextId = 1;
		int droppedCount;

		public bool Enabled { get; private set; }
		/// <summary>When false, <see cref="SetEnabled"/> can never turn writing on.</summary>
		public bool AllowToggle { get; set; } = true;
		public int AuditLimit { get; set; } = 500;
		public object SyncRoot => syncRoot;
		public IReadOnlyList<WriteAuditEntry> Audit => audit;
		public int DroppedAuditCount => droppedCount;

		public void SetEnabled(bool enabled) {
			lock (syncRoot) {
				if (enabled && !AllowToggle)
					throw new McpToolException(McpErrorCode.WriteDisabled,
						"Writing is disabled in the dnSpyCE MCP settings. Enable 'Allow MCP writes' there first.");
				Enabled = enabled;
			}
		}

		public bool SetEnabledResult(bool enabled) {
			SetEnabled(enabled);
			return Enabled;
		}

		public void RequireWrite() {
			if (!Enabled)
				throw new McpToolException(McpErrorCode.WriteDisabled,
					"Write mode is off. Call set_write_mode with enabled=true first.");
		}

		/// <summary>
		/// Runs a write operation while holding the write lock and records an audit entry.
		/// </summary>
		public T Execute<T>(string tool, string assembly, string summary, Func<T> action, Action? undo) {
			lock (syncRoot) {
				RequireWrite();
				var result = action();
				AddEntry(tool, assembly, summary, undo);
				return result;
			}
		}

		public void Execute(string tool, string assembly, string summary, Action action, Action? undo) =>
			Execute<int>(tool, assembly, summary, () => {
				action();
				return 0;
			}, undo);

		void AddEntry(string tool, string assembly, string summary, Action? undo) {
			audit.Add(new WriteAuditEntry(nextId++, tool, assembly, summary, undo));
			while (audit.Count > Math.Max(1, AuditLimit)) {
				audit[0].CanUndo = false;
				audit[0].Undo = null;
				audit.RemoveAt(0);
				droppedCount++;
			}
		}

		/// <summary>
		/// Undoes the most recent entry that still has an undo action.
		/// </summary>
		public bool TryUndoLast(out string message) {
			lock (syncRoot) {
				for (int i = audit.Count - 1; i >= 0; i--) {
					var entry = audit[i];
					if (entry.Undo is null)
						continue;
					try {
						entry.Undo();
					}
					catch (Exception ex) {
						throw new McpToolException(McpErrorCode.UndoFailed,
							"Undo of #" + entry.Id + " (" + entry.Tool + ") failed: " + ex.Message, ex);
					}
					entry.Undo = null;
					entry.CanUndo = false;
					message = "Undid #" + entry.Id + " " + entry.Tool + ": " + entry.Summary;
					return true;
				}
				message = "No write operation can be undone.";
				return false;
			}
		}
	}
}
