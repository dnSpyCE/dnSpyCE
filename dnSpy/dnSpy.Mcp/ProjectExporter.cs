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
using System.Linq;
using System.Text;
using dnlib.DotNet;

namespace dnSpy.Mcp {
	public sealed class ProjectExportResult {
		public string ProjectFile = string.Empty;
		public int TypeFiles;
		public int ResourceFiles;
		public readonly List<string> Errors = new List<string>();
	}

	/// <summary>
	/// Exports a loaded assembly as a compilable C# project (one file per type).
	/// </summary>
	public static class ProjectExporter {
		public static ProjectExportResult Export(IAssemblyProvider session, LoadedAssembly assembly, string outputDirectory, bool includeResources, bool autoRefactor = false) {
			if (session is null)
				throw new ArgumentNullException(nameof(session));
			if (assembly is null)
				throw new ArgumentNullException(nameof(assembly));

			var directory = Path.GetFullPath(outputDirectory);
			try {
				Directory.CreateDirectory(directory);
			}
			catch (Exception ex) {
				throw new McpToolException(McpErrorCode.IoError, "Couldn't create '" + directory + "': " + ex.Message, ex);
			}

			var result = new ProjectExportResult();
			var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			// The export has its own switch: only enable AutoRefactorCode for this export when asked.
			IDisposable? autoRefactorScope = null;
			if (autoRefactor && session is AssemblySession assemblySession)
				autoRefactorScope = assemblySession.EnableAutoRefactorCodeTemporarily();
			try {
			var module = assembly.Module;
			foreach (var type in module.GetTypes()) {
				if (type.IsGlobalModuleType || type.IsNested)
					continue;
				string text;
				try {
					text = session.Decompile(type, "C#");
				}
				catch (Exception ex) {
					result.Errors.Add(type.FullName + ": " + ex.Message);
					continue;
				}
				if (string.IsNullOrWhiteSpace(text))
					continue;

				var fileName = MakeFileName(type, usedNames) + ".cs";
				try {
					File.WriteAllText(Path.Combine(directory, fileName), text, new UTF8Encoding(false));
					result.TypeFiles++;
				}
				catch (Exception ex) {
					result.Errors.Add(type.FullName + ": " + ex.Message);
				}
			}

			if (includeResources) {
				var resourcesDirectory = Path.Combine(directory, "Resources");
				foreach (var resource in module.Resources) {
					if (resource is not EmbeddedResource embedded)
						continue;
					try {
						Directory.CreateDirectory(resourcesDirectory);
						var name = Sanitize(embedded.Name.String);
						if (string.IsNullOrEmpty(name))
							name = "resource" + result.ResourceFiles.ToString(CultureInfo.InvariantCulture);
						File.WriteAllBytes(Path.Combine(resourcesDirectory, name), embedded.CreateReader().ToArray());
						result.ResourceFiles++;
					}
					catch (Exception ex) {
						result.Errors.Add("resource " + resource.Name + ": " + ex.Message);
					}
				}
			}

			var projectName = Sanitize(string.IsNullOrEmpty(assembly.Id) ? "Project" : assembly.Id);
			if (string.IsNullOrEmpty(projectName))
				projectName = "Project";
			var projectFile = Path.Combine(directory, projectName + ".csproj");
			try {
				File.WriteAllText(projectFile, CreateProjectXml(result.ResourceFiles > 0), new UTF8Encoding(false));
				result.ProjectFile = projectFile;
			}
			catch (Exception ex) {
				throw new McpToolException(McpErrorCode.IoError, "Couldn't write '" + projectFile + "': " + ex.Message, ex);
			}
				return result;
			}
			finally {
				autoRefactorScope?.Dispose();
			}
		}

		static string CreateProjectXml(bool includeResources) {
			var sb = new StringBuilder();
			sb.AppendLine("<Project Sdk=\"Microsoft.NET.Sdk\">");
			sb.AppendLine("  <PropertyGroup>");
			sb.AppendLine("    <TargetFramework>net8.0</TargetFramework>");
			sb.AppendLine("    <LangVersion>latest</LangVersion>");
			sb.AppendLine("    <Nullable>disable</Nullable>");
			sb.AppendLine("    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>");
			sb.AppendLine("    <NoWarn>$(NoWarn);CS0108;CS0114;CS0162;CS0169;CS0649;CS1591;CS3021</NoWarn>");
			sb.AppendLine("  </PropertyGroup>");
			if (includeResources) {
				sb.AppendLine("  <ItemGroup>");
				sb.AppendLine("    <EmbeddedResource Include=\"Resources\\*.*\" />");
				sb.AppendLine("  </ItemGroup>");
			}
			sb.AppendLine("</Project>");
			return sb.ToString();
		}

		static string MakeFileName(TypeDef type, HashSet<string> usedNames) {
			var baseName = type.FullName
				.Replace('/', '_')
				.Replace('+', '_');
			baseName = Sanitize(baseName);
			if (string.IsNullOrEmpty(baseName))
				baseName = "Type";
			if (baseName.Length > 100)
				baseName = baseName.Substring(0, 100);
			var candidate = baseName;
			int counter = 2;
			while (!usedNames.Add(candidate))
				candidate = baseName + "_" + counter.ToString(CultureInfo.InvariantCulture);
			return candidate;
		}

		static string Sanitize(string name) {
			var invalid = Path.GetInvalidFileNameChars();
			var sb = new StringBuilder(name.Length);
			foreach (char c in name) {
				if (Array.IndexOf(invalid, c) >= 0 || c == '`' || c == '<' || c == '>' || c == '|')
					sb.Append('_');
				else
					sb.Append(c);
			}
			return sb.ToString().Trim().TrimEnd('.');
		}
	}
}
