/*
    Copyright (C) 2014-2019 de4dot@gmail.com

    This file is part of dnSpy

    dnSpy is free software: you can redistribute it and/or modify
    it under the terms of the GNU General Public License as published by
    the Free Software Foundation, either version 3 of the License, or
    (at your option) any later version.

    dnSpy is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with dnSpy.  If not, see <http://www.gnu.org/licenses/>.
*/

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
#if NET
using System.Runtime.Loader;
#endif

namespace dnSpy.Decompiler.ILSpy11 {
	/// <summary>
	/// Loads <c>dnSpy.Decompiler.ILSpy11.Core.dll</c> (which references ILSpy 11's
	/// ICSharpCode.Decompiler 11.2) in an isolated load context. The old in-repo engine has already
	/// loaded ICSharpCode.Decompiler 2.x in the default context, and .NET only allows one version of
	/// an assembly per context, so 11.2 must live somewhere else. Calls go through reflection and
	/// only use primitive values.
	/// </summary>
	sealed class IsolatedIlSpy11 {
		public static readonly IsolatedIlSpy11 Instance = new IsolatedIlSpy11();

		const string CORE_ASSEMBLY_NAME = "dnSpy.Decompiler.ILSpy11.Core.dll";
		const string CORE_TYPE_NAME = "dnSpy.Decompiler.ILSpy11.Core.IlSpy11Core";

		readonly MethodInfo? decompileTypeMethod;
		readonly MethodInfo? decompileMemberMethod;
		readonly MethodInfo? disassembleTypeMethod;
		readonly MethodInfo? disassembleMemberMethod;
		readonly MethodInfo? getDefaultOptionsMethod;

		public bool IsAvailable => decompileTypeMethod is not null && getDefaultOptionsMethod is not null;

#if NET
		readonly AssemblyLoadContext? loadContext;
#endif

		IsolatedIlSpy11() {
			try {
				string? dir = Path.GetDirectoryName(typeof(IsolatedIlSpy11).Assembly.Location);
				if (string.IsNullOrEmpty(dir))
					return;
				string corePath = Path.Combine(dir!, CORE_ASSEMBLY_NAME);
				if (!File.Exists(corePath))
					return;

#if NET
				loadContext = new IlSpy11LoadContext(dir!);
				Assembly core = loadContext.LoadFromAssemblyPath(corePath);
#else
				// .NET Framework supports loading multiple strong-named versions side by side.
				Assembly core = Assembly.LoadFrom(corePath);
#endif
				Type? coreType = core.GetType(CORE_TYPE_NAME, throwOnError: false);
				if (coreType is null)
					return;
				decompileTypeMethod = coreType.GetMethod("DecompileType", BindingFlags.Public | BindingFlags.Static);
				decompileMemberMethod = coreType.GetMethod("DecompileMember", BindingFlags.Public | BindingFlags.Static);
				disassembleTypeMethod = coreType.GetMethod("DisassembleType", BindingFlags.Public | BindingFlags.Static);
				disassembleMemberMethod = coreType.GetMethod("DisassembleMember", BindingFlags.Public | BindingFlags.Static);
				getDefaultOptionsMethod = coreType.GetMethod("GetDefaultOptions", BindingFlags.Public | BindingFlags.Static);
			}
			catch {
				decompileTypeMethod = null;
				decompileMemberMethod = null;
				disassembleTypeMethod = null;
				disassembleMemberMethod = null;
				getDefaultOptionsMethod = null;
			}
		}

		public IReadOnlyDictionary<string, bool> GetDefaultOptions() {
			try {
				if (getDefaultOptionsMethod?.Invoke(null, null) is Dictionary<string, bool> options)
					return options;
			}
			catch {
			}
			return new Dictionary<string, bool>(StringComparer.Ordinal);
		}

		public string DecompileType(byte[]? image, string? fileName, string? filePath, string? fullTypeName, IReadOnlyDictionary<string, bool> options) {
			var method = decompileTypeMethod ?? throw new InvalidOperationException("ILSpy 11 core assembly could not be loaded");
			try {
				return (string)method.Invoke(null, new object?[] { image, fileName, filePath, fullTypeName, options })!;
			}
			catch (TargetInvocationException ex) when (ex.InnerException is not null) {
				throw ex.InnerException;
			}
		}

		public string DecompileMember(byte[]? image, string? fileName, string? filePath, uint token, IReadOnlyDictionary<string, bool> options) =>
			Invoke(decompileMemberMethod, nameof(DecompileMember), new object?[] { image, fileName, filePath, token, options });

		public string DisassembleType(byte[]? image, string? fileName, string? filePath, uint typeToken, IReadOnlyDictionary<string, bool> options) =>
			Invoke(disassembleTypeMethod, nameof(DisassembleType), new object?[] { image, fileName, filePath, typeToken, options });

		public string DisassembleMember(byte[]? image, string? fileName, string? filePath, uint typeToken, uint memberToken, IReadOnlyDictionary<string, bool> options) =>
			Invoke(disassembleMemberMethod, nameof(DisassembleMember), new object?[] { image, fileName, filePath, typeToken, memberToken, options });

		static string Invoke(MethodInfo? method, string name, object?[] args) {
			if (method is null)
				throw new InvalidOperationException("ILSpy 11 core method not available: " + name);
			try {
				return (string)method.Invoke(null, args)!;
			}
			catch (TargetInvocationException ex) when (ex.InnerException is not null) {
				throw ex.InnerException;
			}
		}

#if NET
		sealed class IlSpy11LoadContext : AssemblyLoadContext {
			// Only the assemblies that actually collide with the old engine (or are private
			// dependencies of ILSpy 11) get loaded here; everything else uses the default context.
			static readonly HashSet<string> isolatedAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
				"ICSharpCode.Decompiler",
				"System.Reflection.Metadata",
				"System.Collections.Immutable",
				"System.Memory",
				"System.Buffers",
				"System.Numerics.Vectors",
				"System.Runtime.CompilerServices.Unsafe",
				"System.Formats.Nrbf",
				"Microsoft.Bcl.HashCode",
			};

			readonly string dir;

			public IlSpy11LoadContext(string dir) : base("dnSpy.Decompiler.ILSpy11") {
				this.dir = dir;
			}

			protected override Assembly? Load(AssemblyName assemblyName) {
				string? name = assemblyName.Name;
				if (name is null || !isolatedAssemblies.Contains(name))
					return null;
				string file = Path.Combine(dir, name + ".dll");
				if (!File.Exists(file))
					return null;
				return LoadFromAssemblyPath(file);
			}
		}
#endif
	}
}
