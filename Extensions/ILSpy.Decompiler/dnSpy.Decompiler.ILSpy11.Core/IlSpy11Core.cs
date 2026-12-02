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
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Threading;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.Disassembler;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.TypeSystem;

namespace dnSpy.Decompiler.ILSpy11.Core {
	/// <summary>
	/// Standalone wrapper around ILSpy 11's decompiler. It only uses primitive values in its public
	/// API so it can be loaded in an isolated <c>AssemblyLoadContext</c> and called through reflection.
	/// </summary>
	public static class IlSpy11Core {
		sealed class OptionInfo {
			public readonly Func<DecompilerSettings, bool> Get;
			public readonly Action<DecompilerSettings, bool> Set;
			public OptionInfo(Func<DecompilerSettings, bool> get, Action<DecompilerSettings, bool> set) {
				Get = get;
				Set = set;
			}
		}

		static readonly Dictionary<string, OptionInfo> optionsMap = CreateOptionsMap();

		static Dictionary<string, OptionInfo> CreateOptionsMap() {
			var d = new Dictionary<string, OptionInfo>(StringComparer.Ordinal);
			void Add(string name, Func<DecompilerSettings, bool> get, Action<DecompilerSettings, bool> set) => d.Add(name, new OptionInfo(get, set));

			Add("anon-methods", s => s.AnonymousMethods, (s, v) => s.AnonymousMethods = v);
			Add("expr-trees", s => s.ExpressionTrees, (s, v) => s.ExpressionTrees = v);
			Add("yield", s => s.YieldReturn, (s, v) => s.YieldReturn = v);
			Add("async", s => s.AsyncAwait, (s, v) => s.AsyncAwait = v);
			Add("auto-props", s => s.AutomaticProperties, (s, v) => s.AutomaticProperties = v);
			Add("auto-events", s => s.AutomaticEvents, (s, v) => s.AutomaticEvents = v);
			Add("using-stmt", s => s.UsingStatement, (s, v) => s.UsingStatement = v);
			Add("foreach-stmt", s => s.ForEachStatement, (s, v) => s.ForEachStatement = v);
			Add("lock-stmt", s => s.LockStatement, (s, v) => s.LockStatement = v);
			Add("switch-string", s => s.SwitchStatementOnString, (s, v) => s.SwitchStatementOnString = v);
			Add("using-decl", s => s.UsingDeclarations, (s, v) => s.UsingDeclarations = v);
			Add("query-expr", s => s.QueryExpressions, (s, v) => s.QueryExpressions = v);
			Add("use-debug-syms", s => s.UseDebugSymbols, (s, v) => s.UseDebugSymbols = v);
			Add("obj-inits", s => s.ObjectOrCollectionInitializers, (s, v) => s.ObjectOrCollectionInitializers = v);
			Add("xml-doc", s => s.ShowXmlDocumentation, (s, v) => s.ShowXmlDocumentation = v);
			Add("inc-dec", s => s.IntroduceIncrementAndDecrement, (s, v) => s.IntroduceIncrementAndDecrement = v);
			Add("make-assign-expr", s => s.MakeAssignmentExpressions, (s, v) => s.MakeAssignmentExpressions = v);
			Add("sort-custom-attrs", s => s.SortCustomAttributes, (s, v) => s.SortCustomAttributes = v);
			Add("nullable-ref-types", s => s.NullableReferenceTypes, (s, v) => s.NullableReferenceTypes = v);
			Add("string-interp", s => s.StringInterpolation, (s, v) => s.StringInterpolation = v);
			Add("local-funcs", s => s.LocalFunctions, (s, v) => s.LocalFunctions = v);
			Add("ranges", s => s.Ranges, (s, v) => s.Ranges = v);
			Add("pattern-matching", s => s.PatternMatching, (s, v) => s.PatternMatching = v);
			Add("switch-expr", s => s.SwitchExpressions, (s, v) => s.SwitchExpressions = v);
			Add("file-scoped-ns", s => s.FileScopedNamespaces, (s, v) => s.FileScopedNamespaces = v);
			Add("utf8-literals", s => s.Utf8StringLiterals, (s, v) => s.Utf8StringLiterals = v);
			Add("record-classes", s => s.RecordClasses, (s, v) => s.RecordClasses = v);
			Add("init-accessors", s => s.InitAccessors, (s, v) => s.InitAccessors = v);
			Add("dynamic", s => s.Dynamic, (s, v) => s.Dynamic = v);
			Add("decimal-constants", s => s.DecimalConstants, (s, v) => s.DecimalConstants = v);
			Add("remove-dead-code", s => s.RemoveDeadCode, (s, v) => s.RemoveDeadCode = v);
			Add("remove-dead-stores", s => s.RemoveDeadStores, (s, v) => s.RemoveDeadStores = v);
			Add("always-braces", s => s.AlwaysUseBraces, (s, v) => s.AlwaysUseBraces = v);
			return d;
		}

		/// <summary>
		/// Returns ILSpy 11's default value for every supported option, keyed by its dnSpy option name.
		/// </summary>
		public static Dictionary<string, bool> GetDefaultOptions() {
			var settings = new DecompilerSettings();
			var result = new Dictionary<string, bool>(StringComparer.Ordinal);
			foreach (var kv in optionsMap)
				result.Add(kv.Key, kv.Value.Get(settings));
			return result;
		}

		/// <summary>
		/// Decompiles one type and returns its C# source code.
		/// </summary>
		/// <param name="image">Assembly bytes, used when <paramref name="filePath"/> is null/doesn't exist</param>
		/// <param name="fileName">Module name used for the in-memory image</param>
		/// <param name="filePath">Existing file path or null</param>
		/// <param name="fullTypeName">Reflection style full type name</param>
		/// <param name="options">Option values keyed by dnSpy option name</param>
		public static string DecompileType(byte[]? image, string? fileName, string? filePath, string? fullTypeName, IReadOnlyDictionary<string, bool>? options) {
			if (string.IsNullOrEmpty(fullTypeName))
				throw new ArgumentException("fullTypeName is empty", nameof(fullTypeName));

			Stream? stream = null;
			try {
				PEFile peFile;
				string resolverName;
				if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath)) {
					peFile = new PEFile(filePath!);
					resolverName = filePath!;
				}
				else {
					if (image is null)
						throw new ArgumentNullException(nameof(image));
					stream = new MemoryStream(image, writable: false);
					string name = string.IsNullOrEmpty(fileName) ? "module.dll" : fileName!;
					peFile = new PEFile(name, stream);
					resolverName = name;
				}

				using (peFile) {
					var settings = new DecompilerSettings();
					ApplyOptions(settings, options);
					var resolver = new UniversalAssemblyResolver(resolverName, throwOnError: false, targetFramework: null);
					var decompiler = new CSharpDecompiler(peFile, resolver, settings);
					return decompiler.DecompileTypeAsString(new FullTypeName(fullTypeName!));
				}
			}
			finally {
				stream?.Dispose();
			}
		}

		static string WithPE(byte[]? image, string? fileName, string? filePath, Func<PEFile, string, string> func) {
			Stream? stream = null;
			try {
				PEFile peFile;
				string resolverName;
				if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath)) {
					peFile = new PEFile(filePath!);
					resolverName = filePath!;
				}
				else {
					if (image is null)
						throw new ArgumentNullException(nameof(image));
					stream = new MemoryStream(image, writable: false);
					string name = string.IsNullOrEmpty(fileName) ? "module.dll" : fileName!;
					peFile = new PEFile(name, stream);
					resolverName = name;
				}
				using (peFile)
					return func(peFile, resolverName);
			}
			finally {
				stream?.Dispose();
			}
		}

		/// <summary>
		/// Decompiles a single member (method/field/property/event/type) identified by its metadata token.
		/// </summary>
		public static string DecompileMember(byte[]? image, string? fileName, string? filePath, uint token, IReadOnlyDictionary<string, bool>? options) =>
			WithPE(image, fileName, filePath, (peFile, resolverName) => {
				var settings = new DecompilerSettings();
				ApplyOptions(settings, options);
				var resolver = new UniversalAssemblyResolver(resolverName, throwOnError: false, targetFramework: null);
				var decompiler = new CSharpDecompiler(peFile, resolver, settings);
				var handle = MetadataTokens.EntityHandle(unchecked((int)token));
				return decompiler.DecompileAsString(handle);
			});

		/// <summary>
		/// Disassembles a whole type to IL text.
		/// </summary>
		public static string DisassembleType(byte[]? image, string? fileName, string? filePath, uint typeToken, IReadOnlyDictionary<string, bool>? options) =>
			WithPE(image, fileName, filePath, (peFile, _) => {
				var output = new PlainTextOutput();
				var disassembler = CreateDisassembler(output, options);
				disassembler.DisassembleType(peFile, MetadataTokens.TypeDefinitionHandle(unchecked((int)typeToken)));
				return output.ToString();
			});

		/// <summary>
		/// Disassembles a single member to IL text, falling back to the declaring type on unknown tokens.
		/// </summary>
		public static string DisassembleMember(byte[]? image, string? fileName, string? filePath, uint typeToken, uint memberToken, IReadOnlyDictionary<string, bool>? options) =>
			WithPE(image, fileName, filePath, (peFile, _) => {
				var output = new PlainTextOutput();
				var disassembler = CreateDisassembler(output, options);
				var handle = MetadataTokens.EntityHandle(unchecked((int)memberToken));
				switch (handle.Kind) {
				case HandleKind.MethodDefinition:
					disassembler.DisassembleMethod(peFile, (MethodDefinitionHandle)handle);
					break;
				case HandleKind.FieldDefinition:
					disassembler.DisassembleField(peFile, (FieldDefinitionHandle)handle);
					break;
				case HandleKind.PropertyDefinition:
					disassembler.DisassembleProperty(peFile, (PropertyDefinitionHandle)handle);
					break;
				case HandleKind.EventDefinition:
					disassembler.DisassembleEvent(peFile, (EventDefinitionHandle)handle);
					break;
				default:
					disassembler.DisassembleType(peFile, MetadataTokens.TypeDefinitionHandle(unchecked((int)typeToken)));
					break;
				}
				return output.ToString();
			});

		static ReflectionDisassembler CreateDisassembler(ITextOutput output, IReadOnlyDictionary<string, bool>? options) {
			bool Get(string name, bool defaultValue) =>
				options is not null && options.TryGetValue(name, out bool value) ? value : defaultValue;
			var bodyDisassembler = new MethodBodyDisassembler(output, CancellationToken.None) {
				DetectControlStructure = Get("detect-control-structure", false),
				ShowSequencePoints = Get("show-sequence-points", false),
				ShowMetadataTokens = Get("show-metadata-tokens", true),
				ShowMetadataTokensInBase10 = Get("show-metadata-tokens-base10", false),
				ShowRawRVAOffsetAndBytes = Get("show-raw-rva", false),
			};
			return new ReflectionDisassembler(output, bodyDisassembler, CancellationToken.None);
		}

		static void ApplyOptions(DecompilerSettings settings, IReadOnlyDictionary<string, bool>? options) {
			if (options is null)
				return;
			foreach (var kv in options) {
				if (optionsMap.TryGetValue(kv.Key, out var info))
					info.Set(settings, kv.Value);
			}
		}
	}
}
