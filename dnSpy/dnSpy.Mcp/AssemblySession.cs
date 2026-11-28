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
using System.Reflection;
using dnlib.DotNet;
using dnSpy.Contracts.Decompiler;
using dnSpy.Contracts.Text;

namespace dnSpy.Mcp {
	/// <summary>
	/// Source of assemblies used by the MCP tools. The stdio server uses
	/// <see cref="AssemblySession"/> (dnlib only); the in-process GUI server uses a provider that
	/// reads the documents dnSpy has open, so MCP and the GUI share the same session.
	/// </summary>
	public interface IAssemblyProvider {
		IReadOnlyList<LoadedAssembly> Loaded { get; }
		LoadedAssembly Get(string? assembly);
		LoadedAssembly Open(string path);
		IReadOnlyList<LoadedAssembly> LoadReferences(LoadedAssembly assembly);
		string Decompile(object member, string? language);
	}

	public sealed class LoadedAssembly {
		public string Id { get; }
		public string Path { get; }
		public ModuleDefMD Module { get; }

		public LoadedAssembly(string id, string path, ModuleDefMD module) {
			Id = id;
			Path = path;
			Module = module;
		}
	}

	/// <summary>
	/// Loads assemblies with dnlib and decompiles them with dnSpy's decompiler engine.
	/// Same approach as dnSpy.Console.exe.
	/// </summary>
	public sealed class AssemblySession : IAssemblyProvider, IDisposable {
		const string DECOMPILER_ASSEMBLY_NAME = "dnSpy.Decompiler.ILSpy.Core";

		readonly ModuleContext moduleContext;
		readonly AssemblyResolver assemblyResolver;
		readonly Dictionary<string, LoadedAssembly> byPath = new Dictionary<string, LoadedAssembly>(StringComparer.OrdinalIgnoreCase);
		readonly List<LoadedAssembly> loaded = new List<LoadedAssembly>();
		LoadedAssembly? lastLoaded;
		List<IDecompiler>? languages;

		public AssemblySession() {
			moduleContext = ModuleDef.CreateModuleContext();
			assemblyResolver = (AssemblyResolver)moduleContext.AssemblyResolver;
			assemblyResolver.EnableFrameworkRedirect = false;
			assemblyResolver.FindExactMatch = true;
			assemblyResolver.EnableTypeDefCache = true;
		}

		public IReadOnlyList<LoadedAssembly> Loaded => loaded;

		public LoadedAssembly Open(string path) {
			if (string.IsNullOrWhiteSpace(path))
				throw new ArgumentException("path is empty");

			string fullPath;
			try {
				fullPath = System.IO.Path.GetFullPath(path);
			}
			catch (Exception ex) {
				throw new McpToolException(McpErrorCode.InvalidArgument, $"Invalid path '{path}': {ex.Message}", ex);
			}
			if (!File.Exists(fullPath))
				throw new McpToolException(McpErrorCode.NotFound, $"File not found: {fullPath}");

			if (byPath.TryGetValue(fullPath, out var existing)) {
				lastLoaded = existing;
				return existing;
			}

			try {
				var dir = System.IO.Path.GetDirectoryName(fullPath);
				if (!string.IsNullOrEmpty(dir))
					assemblyResolver.PreSearchPaths.Add(dir);
				var module = ModuleDefMD.Load(fullPath, moduleContext);
				module.EnableTypeDefFindCache = true;
				assemblyResolver.AddToCache(module);

				var assemblyName = module.Assembly?.Name?.String;
				var id = string.IsNullOrEmpty(assemblyName) ? System.IO.Path.GetFileNameWithoutExtension(fullPath) : assemblyName!;
				var la = new LoadedAssembly(id, fullPath, module);
				byPath[fullPath] = la;
				loaded.Add(la);
				lastLoaded = la;
				return la;
			}
			catch (Exception ex) {
				throw new McpToolException(McpErrorCode.IoError, $"Couldn't load assembly '{fullPath}': {ex.Message}", ex);
			}
		}

		public IReadOnlyList<LoadedAssembly> LoadReferences(LoadedAssembly assembly) {
			if (assembly is null)
				throw new ArgumentNullException(nameof(assembly));
			var results = new List<LoadedAssembly>();
			var previousLastLoaded = lastLoaded;
			var directory = System.IO.Path.GetDirectoryName(assembly.Path);
			if (!string.IsNullOrEmpty(directory) && !assemblyResolver.PreSearchPaths.Contains(directory))
				assemblyResolver.PreSearchPaths.Add(directory);

			foreach (var assemblyRef in assembly.Module.GetAssemblyRefs()) {
				try {
					var resolved = assemblyResolver.Resolve(assemblyRef, assembly.Module);
					var location = resolved?.ManifestModule?.Location;
					if (!string.IsNullOrEmpty(location) && File.Exists(location) &&
						!string.Equals(System.IO.Path.GetFullPath(location), assembly.Path, StringComparison.OrdinalIgnoreCase)) {
						results.Add(Open(location!));
						continue;
					}
				}
				catch {
					// Fall through to directory probing.
				}

				if (string.IsNullOrEmpty(directory))
					continue;
				foreach (var extension in new[] { ".dll", ".exe" }) {
					var probe = System.IO.Path.Combine(directory!, assemblyRef.Name.String + extension);
					if (!File.Exists(probe))
						continue;
					try {
						results.Add(Open(probe));
						break;
					}
					catch {
						// Not a managed assembly; keep probing.
					}
				}
			}
			lastLoaded = previousLastLoaded;
			return results;
		}

		public LoadedAssembly Get(string? assembly) {
			if (string.IsNullOrEmpty(assembly)) {
				if (lastLoaded is null)
					throw new McpToolException(McpErrorCode.NotFound, "No assembly is open. Call open_assembly first.");
				return lastLoaded;
			}

			if (byPath.TryGetValue(assembly!, out var byFull))
				return byFull;

			foreach (var a in loaded) {
				if (string.Equals(a.Id, assembly, StringComparison.OrdinalIgnoreCase))
					return a;
				if (string.Equals(System.IO.Path.GetFileName(a.Path), assembly, StringComparison.OrdinalIgnoreCase))
					return a;
				if (string.Equals(System.IO.Path.GetFileNameWithoutExtension(a.Path), assembly, StringComparison.OrdinalIgnoreCase))
					return a;
			}

			throw new McpToolException(McpErrorCode.NotFound, $"Assembly '{assembly}' is not open. Call open_assembly first.");
		}

		public IReadOnlyList<IDecompiler> Languages {
			get {
				if (languages is null)
					languages = LoadLanguages();
				return languages;
			}
		}

		public IDecompiler GetDecompiler(string? language) {
			var langs = Languages;
			if (string.IsNullOrWhiteSpace(language))
				return GetCSharp(langs);

			var name = language!.Trim();
			if (EqualsName(name, "C#") || EqualsName(name, "CSharp") || EqualsName(name, "cs"))
				return GetCSharp(langs);

			if (EqualsName(name, "IL")) {
				foreach (var l in langs) {
					if (EqualsName(l.GenericNameUI, "IL"))
						return l;
				}
			}

			throw new InvalidOperationException("Unsupported language '" + language + "'. Supported languages: C#, IL.");
		}

		static bool EqualsName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		static IDecompiler GetCSharp(IReadOnlyList<IDecompiler> langs) {
			foreach (var l in langs) {
				if (EqualsName(l.GenericNameUI, "C#"))
					return l;
			}
			return langs[0];
		}

		static List<IDecompiler> LoadLanguages() {
			var list = new List<IDecompiler>();
			var asm = LoadDecompilerAssembly();
			foreach (var type in asm.GetTypes()) {
				if (type.IsAbstract || type.IsInterface || type.IsGenericTypeDefinition)
					continue;
				if (!typeof(IDecompilerProvider).IsAssignableFrom(type))
					continue;
				try {
					var provider = Activator.CreateInstance(type) as IDecompilerProvider;
					if (provider is null)
						continue;
					foreach (var lang in provider.Create())
						list.Add(lang);
				}
				catch {
					// A provider can fail if its settings service isn't available; ignore it.
				}
			}
			list.Sort((a, b) => a.OrderUI.CompareTo(b.OrderUI));
			if (list.Count == 0)
				throw new InvalidOperationException($"No decompilers found in {DECOMPILER_ASSEMBLY_NAME}.dll");
			return list;
		}

		static Assembly LoadDecompilerAssembly() {
			foreach (var asm in AppDomain.CurrentDomain.GetAssemblies()) {
				if (string.Equals(asm.GetName().Name, DECOMPILER_ASSEMBLY_NAME, StringComparison.Ordinal))
					return asm;
			}

			try {
				return Assembly.Load(DECOMPILER_ASSEMBLY_NAME);
			}
			catch {
			}

			var path = System.IO.Path.Combine(AppContext.BaseDirectory, DECOMPILER_ASSEMBLY_NAME + ".dll");
			if (File.Exists(path))
				return Assembly.LoadFrom(path);

			throw new InvalidOperationException($"Couldn't load {DECOMPILER_ASSEMBLY_NAME}.dll. " +
				"Build dnSpy.Mcp or copy it next to dnSpy.Mcp.exe.");
		}

		/// <summary>
		/// Temporarily enables AutoRefactorCode on all decompiler settings and restores
		/// the previous values when the returned object is disposed.
		/// </summary>
		public IDisposable EnableAutoRefactorCodeTemporarily() {
			var restore = new List<Action>();
			foreach (var lang in Languages) {
				try {
					object? settings = lang.GetType().GetProperty("Settings")?.GetValue(lang);
					// CSharpVBDecompilerSettings wraps the real DecompilerSettings.
					settings = settings?.GetType().GetProperty("Settings")?.GetValue(settings) ?? settings;
					var prop = settings?.GetType().GetProperty("AutoRefactorCode");
					if (prop is null || !prop.CanWrite)
						continue;
					object? oldValue = prop.GetValue(settings);
					prop.SetValue(settings, true);
					var capturedProp = prop;
					var capturedSettings = settings;
					restore.Add(() => capturedProp.SetValue(capturedSettings, oldValue));
				}
				catch {
				}
			}
			return new RestoreSettings(restore);
		}

		sealed class RestoreSettings : IDisposable {
			readonly List<Action> restore;
			public RestoreSettings(List<Action> restore) => this.restore = restore;
			public void Dispose() {
				for (int i = restore.Count - 1; i >= 0; i--) {
					try {
						restore[i]();
					}
					catch {
					}
				}
			}
		}

		public string Decompile(object member, string? language) {
			var lang = GetDecompiler(language);
			var sw = new StringWriter();
			var output = new TextWriterDecompilerOutput(sw, new Indenter(4, 4, true));
			var ctx = new DecompilationContext();
			switch (member) {
			case TypeDef type:
				lang.Decompile(type, output, ctx);
				break;
			case MethodDef method:
				lang.Decompile(method, output, ctx);
				break;
			case FieldDef field:
				lang.Decompile(field, output, ctx);
				break;
			case PropertyDef property:
				lang.Decompile(property, output, ctx);
				break;
			case EventDef ev:
				lang.Decompile(ev, output, ctx);
				break;
			case ModuleDef module:
				lang.Decompile(module, output, ctx);
				break;
			case AssemblyDef assembly:
				lang.Decompile(assembly, output, ctx);
				break;
			default:
				throw new InvalidOperationException("Unsupported member type: " + member.GetType().FullName);
			}
			return sw.ToString();
		}

		public static TypeDef? TryResolveType(ModuleDef module, string name, out string? error) {
			error = null;
			if (string.IsNullOrWhiteSpace(name)) {
				error = "Type name is empty.";
				return null;
			}

			var n = name.Trim();
			if (n.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) {
				if (!TryParseHexToken(n, out uint token)) {
					error = $"Invalid token '{name}'.";
					return null;
				}
				if (module.ResolveToken(token) is TypeDef typeByToken)
					return typeByToken;
				error = $"Token 0x{token:X8} isn't a TypeDef.";
				return null;
			}

			var all = module.GetTypes().ToList();
			var variants = new[] { n, n.Replace('+', '/'), n.Replace('/', '+') };

			foreach (var v in variants) {
				foreach (var t in all) {
					if (t.FullName == v || t.ReflectionFullName == v)
						return t;
				}
			}
			foreach (var v in variants) {
				foreach (var t in all) {
					if (string.Equals(t.FullName, v, StringComparison.OrdinalIgnoreCase) ||
						string.Equals(t.ReflectionFullName, v, StringComparison.OrdinalIgnoreCase))
						return t;
				}
			}

			var byName = all.Where(t => string.Equals(t.Name.String, n, StringComparison.OrdinalIgnoreCase)).ToList();
			if (byName.Count == 1)
				return byName[0];
			if (byName.Count > 1) {
				error = "Type name is ambiguous. Candidates:\n" +
					string.Join("\n", byName.Take(20).Select(t => "  " + t.FullName));
				return null;
			}

			error = $"Type '{name}' not found.";
			return null;
		}

		public static MethodDef? TryResolveMethod(TypeDef type, string name, out string? error) {
			error = null;
			if (string.IsNullOrWhiteSpace(name)) {
				error = "Method name is empty.";
				return null;
			}

			var methods = EnumerateMethods(type).ToList();
			if (methods.Count == 0) {
				error = $"Type '{type.FullName}' has no methods.";
				return null;
			}

			var n = name.Trim();
			var matches = methods.Where(m => m.Name.String == n || m.FullName == n).ToList();
			if (matches.Count == 0) {
				matches = methods.Where(m =>
					string.Equals(m.Name.String, n, StringComparison.OrdinalIgnoreCase) ||
					string.Equals(m.FullName, n, StringComparison.OrdinalIgnoreCase)).ToList();
			}
			if (matches.Count == 0) {
				matches = methods.Where(m =>
					m.FullName.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
			}

			if (matches.Count == 1)
				return matches[0];
			if (matches.Count > 1) {
				error = $"Method '{name}' is ambiguous in '{type.FullName}'. Candidates:\n" +
					string.Join("\n", matches.Take(30).Select(m => "  " + m.FullName));
				return null;
			}

			error = $"Method '{name}' not found in '{type.FullName}'.";
			return null;
		}

		static IEnumerable<MethodDef> EnumerateMethods(TypeDef type) {
			foreach (var method in type.Methods)
				yield return method;
			foreach (var nested in type.NestedTypes) {
				foreach (var method in EnumerateMethods(nested))
					yield return method;
			}
		}

		static bool TryParseHexToken(string s, out uint token) {
			s = s.Substring(2);
			return uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out token);
		}

		public void Dispose() {
			foreach (var a in loaded)
				a.Module.Dispose();
		}
	}
}
