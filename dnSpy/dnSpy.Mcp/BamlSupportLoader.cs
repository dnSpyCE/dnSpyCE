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
using System.Reflection;
using System.Resources;
using System.Text;
using System.Threading;
using dnlib.DotNet;
using dnSpy.Contracts.Decompiler;

namespace dnSpy.Mcp {
	public sealed class BamlResource {
		public string Name { get; }
		public byte[] Data { get; }

		public BamlResource(string name, byte[] data) {
			Name = name;
			Data = data;
		}
	}

	/// <summary>
	/// Finds BAML streams inside embedded resources and <c>*.g.resources</c> packs, and decompiles
	/// them to XAML.
	/// </summary>
	public static class BamlResources {
		const string BAML_EXTENSION = ".baml";
		const string RESOURCES_EXTENSION = ".g.resources";

		public static IReadOnlyList<BamlResource> Find(LoadedAssembly assembly) {
			var result = new List<BamlResource>();
			foreach (var resource in assembly.Module.Resources) {
				if (resource is not EmbeddedResource embedded)
					continue;
				var resourceName = embedded.Name.String;
				byte[] data;
				try {
					data = ReadBytes(embedded);
				}
				catch {
					continue;
				}

				if (resourceName.EndsWith(BAML_EXTENSION, StringComparison.OrdinalIgnoreCase)) {
					result.Add(new BamlResource(resourceName, data));
					continue;
				}
				if (!resourceName.EndsWith(RESOURCES_EXTENSION, StringComparison.OrdinalIgnoreCase))
					continue;

				foreach (var entry in ReadResourcePack(data)) {
					if (!entry.Key.EndsWith(BAML_EXTENSION, StringComparison.OrdinalIgnoreCase))
						continue;
					result.Add(new BamlResource(resourceName + "!/" + entry.Key, entry.Value));
				}
			}
			return result;
		}

		public static string FormatList(LoadedAssembly assembly) {
			var baml = Find(assembly);
			var sb = new StringBuilder();
			sb.AppendLine("BAML resources: " + baml.Count.ToString(CultureInfo.InvariantCulture));
			foreach (var resource in baml)
				sb.AppendLine(resource.Name + "\t" + resource.Data.Length.ToString(CultureInfo.InvariantCulture) + " bytes");
			return sb.ToString();
		}

		public static string Decompile(IBamlDecompiler decompiler, LoadedAssembly assembly, string resourceName) {
			var resource = FindResource(assembly, resourceName) ??
				throw new McpToolException(McpErrorCode.NotFound, "BAML resource '" + resourceName + "' wasn't found.");
			try {
				using (var output = new MemoryStream()) {
					decompiler.Decompile(assembly.Module, resource.Data, CancellationToken.None,
						BamlDecompilerOptions.CreateCSharp(),
						output,
						new XamlOutputOptions { IndentChars = "  ", NewLineChars = "\r\n" });
					return Encoding.UTF8.GetString(output.ToArray());
				}
			}
			catch (McpToolException) {
				throw;
			}
			catch (Exception ex) {
				throw new McpToolException(McpErrorCode.Internal,
					"BAML decompilation failed for '" + resourceName + "': " + ex.Message, ex);
			}
		}

		static BamlResource? FindResource(LoadedAssembly assembly, string resourceName) {
			var all = Find(assembly);
			foreach (var resource in all) {
				if (string.Equals(resource.Name, resourceName, StringComparison.OrdinalIgnoreCase))
					return resource;
			}
			foreach (var resource in all) {
				var separator = resource.Name.IndexOf("!/", StringComparison.Ordinal);
				var shortName = separator < 0 ? resource.Name : resource.Name.Substring(separator + 2);
				if (string.Equals(shortName, resourceName, StringComparison.OrdinalIgnoreCase))
					return resource;
				if (resource.Name.EndsWith("/" + resourceName, StringComparison.OrdinalIgnoreCase))
					return resource;
			}
			return null;
		}

		static byte[] ReadBytes(EmbeddedResource resource) {
			var reader = resource.CreateReader();
			return reader.ToArray();
		}

		static IEnumerable<KeyValuePair<string, byte[]>> ReadResourcePack(byte[] data) {
			var entries = new List<KeyValuePair<string, byte[]>>();
			try {
				using (var stream = new MemoryStream(data))
				using (var reader = new ResourceReader(stream)) {
					var enumerator = reader.GetEnumerator();
					while (enumerator.MoveNext()) {
						if (enumerator.Key is not string key)
							continue;
						var bytes = enumerator.Value as byte[];
						if (bytes is null && enumerator.Value is Stream valueStream) {
							using (var buffer = new MemoryStream()) {
								valueStream.CopyTo(buffer);
								bytes = buffer.ToArray();
							}
						}
						if (bytes is not null)
							entries.Add(new KeyValuePair<string, byte[]>(key, bytes));
					}
				}
			}
			catch {
				// Not a .resources pack; ignore it.
			}
			return entries;
		}
	}

	sealed class ReflectionBamlSupport : IBamlSupport {
		readonly IBamlDecompiler decompiler;

		public ReflectionBamlSupport(IBamlDecompiler decompiler) {
			this.decompiler = decompiler ?? throw new ArgumentNullException(nameof(decompiler));
		}

		public string ListBamlResources(LoadedAssembly assembly) => BamlResources.FormatList(assembly);

		public string DecompileBaml(LoadedAssembly assembly, string resourceName) =>
			BamlResources.Decompile(decompiler, assembly, resourceName);
	}

	public static class BamlSupportLoader {
		const string ASSEMBLY_NAME = "dnSpy.BamlDecompiler.x";
		const string TYPE_NAME = "dnSpy.BamlDecompiler.BamlDecompiler";

		/// <summary>
		/// Creates a BAML support instance from <c>dnSpy.BamlDecompiler.x</c>, or null when it isn't
		/// available.
		/// </summary>
		public static IBamlSupport? TryCreate() {
			try {
				var assembly = FindAssembly();
				if (assembly is null)
					return null;
				var type = assembly.GetType(TYPE_NAME, false);
				if (type is null)
					return null;
				if (Activator.CreateInstance(type) is not IBamlDecompiler decompiler)
					return null;
				return new ReflectionBamlSupport(decompiler);
			}
			catch {
				return null;
			}
		}

		static Assembly? FindAssembly() {
			foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies()) {
				if (string.Equals(assembly.GetName().Name, ASSEMBLY_NAME, StringComparison.Ordinal))
					return assembly;
			}
			try {
				return Assembly.Load(ASSEMBLY_NAME);
			}
			catch {
			}
			var path = Path.Combine(AppContext.BaseDirectory, ASSEMBLY_NAME + ".dll");
			if (File.Exists(path)) {
				try {
					return Assembly.LoadFrom(path);
				}
				catch {
				}
			}
			return null;
		}
	}
}
