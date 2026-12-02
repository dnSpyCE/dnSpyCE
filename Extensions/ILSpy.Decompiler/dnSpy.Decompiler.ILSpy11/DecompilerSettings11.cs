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
using System.Linq;
using dnSpy.Contracts.Decompiler;
using dnSpy.Decompiler.Settings;

namespace dnSpy.Decompiler.ILSpy11 {
	/// <summary>
	/// ILSpy 11 decompiler settings. Values are kept as a string/bool dictionary because the actual
	/// ILSpy <c>DecompilerSettings</c> lives in an isolated load context and can't be referenced from
	/// here. The dictionary is handed to the core assembly when a type gets decompiled.
	/// </summary>
	sealed class DecompilerSettings11 : DecompilerSettingsBase {
		// These must be initialized before Instance, whose constructor calls CreateOptions().
		static readonly Guid NullableReferenceTypes_GUID = new Guid("5C2D9A11-4B7E-4F3A-9D78-1A2B3C4D5E01");
		const string NullableReferenceTypes_NAME = "nullable-ref-types";
		static readonly Guid StringInterpolation_GUID = new Guid("5C2D9A11-4B7E-4F3A-9D78-1A2B3C4D5E02");
		const string StringInterpolation_NAME = "string-interp";
		static readonly Guid LocalFunctions_GUID = new Guid("5C2D9A11-4B7E-4F3A-9D78-1A2B3C4D5E03");
		const string LocalFunctions_NAME = "local-funcs";
		static readonly Guid Ranges_GUID = new Guid("5C2D9A11-4B7E-4F3A-9D78-1A2B3C4D5E04");
		const string Ranges_NAME = "ranges";
		static readonly Guid PatternMatching_GUID = new Guid("5C2D9A11-4B7E-4F3A-9D78-1A2B3C4D5E05");
		const string PatternMatching_NAME = "pattern-matching";
		static readonly Guid SwitchExpressions_GUID = new Guid("5C2D9A11-4B7E-4F3A-9D78-1A2B3C4D5E06");
		const string SwitchExpressions_NAME = "switch-expr";
		static readonly Guid FileScopedNamespaces_GUID = new Guid("5C2D9A11-4B7E-4F3A-9D78-1A2B3C4D5E07");
		const string FileScopedNamespaces_NAME = "file-scoped-ns";
		static readonly Guid Utf8StringLiterals_GUID = new Guid("5C2D9A11-4B7E-4F3A-9D78-1A2B3C4D5E08");
		const string Utf8StringLiterals_NAME = "utf8-literals";
		static readonly Guid RecordClasses_GUID = new Guid("5C2D9A11-4B7E-4F3A-9D78-1A2B3C4D5E09");
		const string RecordClasses_NAME = "record-classes";
		static readonly Guid InitAccessors_GUID = new Guid("5C2D9A11-4B7E-4F3A-9D78-1A2B3C4D5E0A");
		const string InitAccessors_NAME = "init-accessors";
		static readonly Guid Dynamic_GUID = new Guid("5C2D9A11-4B7E-4F3A-9D78-1A2B3C4D5E0B");
		const string Dynamic_NAME = "dynamic";
		static readonly Guid DecimalConstants_GUID = new Guid("5C2D9A11-4B7E-4F3A-9D78-1A2B3C4D5E0C");
		const string DecimalConstants_NAME = "decimal-constants";
		static readonly Guid RemoveDeadCode_GUID = new Guid("5C2D9A11-4B7E-4F3A-9D78-1A2B3C4D5E0D");
		const string RemoveDeadCode_NAME = "remove-dead-code";
		static readonly Guid RemoveDeadStores_GUID = new Guid("5C2D9A11-4B7E-4F3A-9D78-1A2B3C4D5E0E");
		const string RemoveDeadStores_NAME = "remove-dead-stores";
		static readonly Guid AlwaysUseBraces_GUID = new Guid("5C2D9A11-4B7E-4F3A-9D78-1A2B3C4D5E0F");
		const string AlwaysUseBraces_NAME = "always-braces";

		readonly Dictionary<string, bool> values;
		readonly IDecompilerOption[] options;

		/// <summary>
		/// Current option values, keyed by option name. Passed to the isolated ILSpy 11 core.
		/// </summary>
		public IReadOnlyDictionary<string, bool> OptionValues => values;

		public override int Version => version;
		int version;

		public override event EventHandler? VersionChanged;

		DecompilerSettings11() : this(null) { }

		DecompilerSettings11(IReadOnlyDictionary<string, bool>? defaults) {
			if (defaults is null)
				defaults = IsolatedIlSpy11.Instance.GetDefaultOptions();
			values = new Dictionary<string, bool>(StringComparer.Ordinal);
			foreach (var kv in defaults)
				values[kv.Key] = kv.Value;
			options = CreateOptions().ToArray();
		}

		bool GetValue(string name) => values.TryGetValue(name, out bool value) ? value : true;

		void SetValue(string name, bool value) {
			if (values.TryGetValue(name, out bool oldValue) && oldValue == value)
				return;
			values[name] = value;
			version++;
			VersionChanged?.Invoke(this, EventArgs.Empty);
		}

		public override DecompilerSettingsBase Clone() => new DecompilerSettings11(values);

		public override IEnumerable<IDecompilerOption> Options => options;

		IEnumerable<IDecompilerOption> CreateOptions() {
			yield return CreateOption(DecompilerOptionConstants.AnonymousMethods_GUID, DecompilerOptionConstants.AnonymousMethods_NAME,
				"Decompile anonymous methods and lambda expressions");
			yield return CreateOption(DecompilerOptionConstants.ExpressionTrees_GUID, DecompilerOptionConstants.ExpressionTrees_NAME,
				"Decompile expression trees");
			yield return CreateOption(DecompilerOptionConstants.YieldReturn_GUID, DecompilerOptionConstants.YieldReturn_NAME,
				"Decompile enumerators to yield return statements");
			yield return CreateOption(DecompilerOptionConstants.AsyncAwait_GUID, DecompilerOptionConstants.AsyncAwait_NAME,
				"Decompile async methods to async/await");
			yield return CreateOption(DecompilerOptionConstants.AutomaticProperties_GUID, DecompilerOptionConstants.AutomaticProperties_NAME,
				"Decompile simple properties to automatic properties");
			yield return CreateOption(DecompilerOptionConstants.AutomaticEvents_GUID, DecompilerOptionConstants.AutomaticEvents_NAME,
				"Decompile simple events to automatic events");
			yield return CreateOption(DecompilerOptionConstants.UsingStatement_GUID, DecompilerOptionConstants.UsingStatement_NAME,
				"Decompile try/finally dispose blocks to using statements");
			yield return CreateOption(DecompilerOptionConstants.ForEachStatement_GUID, DecompilerOptionConstants.ForEachStatement_NAME,
				"Decompile enumerator loops to foreach statements");
			yield return CreateOption(DecompilerOptionConstants.LockStatement_GUID, DecompilerOptionConstants.LockStatement_NAME,
				"Decompile Monitor.Enter/Exit pairs to lock statements");
			yield return CreateOption(DecompilerOptionConstants.SwitchStatementOnString_GUID, DecompilerOptionConstants.SwitchStatementOnString_NAME,
				"Decompile string comparisons to switch statements");
			yield return CreateOption(DecompilerOptionConstants.UsingDeclarations_GUID, DecompilerOptionConstants.UsingDeclarations_NAME,
				"Add using declarations (C# 8)");
			yield return CreateOption(DecompilerOptionConstants.QueryExpressions_GUID, DecompilerOptionConstants.QueryExpressions_NAME,
				"Decompile LINQ method calls to query expressions");
			yield return CreateOption(DecompilerOptionConstants.UseDebugSymbols_GUID, DecompilerOptionConstants.UseDebugSymbols_NAME,
				"Use local variable and parameter names from the PDB symbol file");
			yield return CreateOption(DecompilerOptionConstants.ObjectOrCollectionInitializers_GUID, DecompilerOptionConstants.ObjectOrCollectionInitializers_NAME,
				"Decompile to object and collection initializers");
			yield return CreateOption(DecompilerOptionConstants.ShowXmlDocumentation_GUID, DecompilerOptionConstants.ShowXmlDocumentation_NAME,
				"Show XML documentation comments");
			yield return CreateOption(DecompilerOptionConstants.IntroduceIncrementAndDecrement_GUID, DecompilerOptionConstants.IntroduceIncrementAndDecrement_NAME,
				"Introduce increment/decrement operators");
			yield return CreateOption(DecompilerOptionConstants.MakeAssignmentExpressions_GUID, DecompilerOptionConstants.MakeAssignmentExpressions_NAME,
				"Make assignments expressions");
			yield return CreateOption(DecompilerOptionConstants.SortCustomAttributes_GUID, DecompilerOptionConstants.SortCustomAttributes_NAME,
				"Sort custom attributes");

			yield return CreateOption(NullableReferenceTypes_GUID, NullableReferenceTypes_NAME,
				"Decompile nullable reference types (C# 8)");
			yield return CreateOption(StringInterpolation_GUID, StringInterpolation_NAME,
				"Decompile string.Format calls to string interpolation");
			yield return CreateOption(LocalFunctions_GUID, LocalFunctions_NAME,
				"Decompile to local functions");
			yield return CreateOption(Ranges_GUID, Ranges_NAME,
				"Decompile to range expressions (C# 8)");
			yield return CreateOption(PatternMatching_GUID, PatternMatching_NAME,
				"Decompile to pattern matching expressions");
			yield return CreateOption(SwitchExpressions_GUID, SwitchExpressions_NAME,
				"Decompile to switch expressions (C# 8)");
			yield return CreateOption(FileScopedNamespaces_GUID, FileScopedNamespaces_NAME,
				"Use file scoped namespaces (C# 10)");
			yield return CreateOption(Utf8StringLiterals_GUID, Utf8StringLiterals_NAME,
				"Decompile to UTF-8 string literals (C# 11)");
			yield return CreateOption(RecordClasses_GUID, RecordClasses_NAME,
				"Decompile to record classes (C# 9)");
			yield return CreateOption(InitAccessors_GUID, InitAccessors_NAME,
				"Decompile to init accessors (C# 9)");
			yield return CreateOption(Dynamic_GUID, Dynamic_NAME,
				"Decompile to dynamic");
			yield return CreateOption(DecimalConstants_GUID, DecimalConstants_NAME,
				"Decompile to decimal constants");
			yield return CreateOption(RemoveDeadCode_GUID, RemoveDeadCode_NAME,
				"Remove dead code");
			yield return CreateOption(RemoveDeadStores_GUID, RemoveDeadStores_NAME,
				"Remove dead stores");
			yield return CreateOption(AlwaysUseBraces_GUID, AlwaysUseBraces_NAME,
				"Always use braces for bodies");
		}

		IDecompilerOption CreateOption(Guid guid, string name, string description) =>
			new DecompilerOption<bool>(guid, () => GetValue(name), value => SetValue(name, value)) {
				Name = name,
				Description = zhDescriptions.TryGetValue(name, out var zh) ? zh : description,
			};

		static readonly Dictionary<string, string> zhDescriptions = new Dictionary<string, string>(StringComparer.Ordinal) {
			{ "anon-methods", "反编译匿名方法与 Lambda 表达式" },
			{ "expr-trees", "反编译表达式树" },
			{ "yield", "将枚举器还原为 yield return" },
			{ "async", "将异步方法还原为 async/await" },
			{ "auto-props", "将简单属性还原为自动属性" },
			{ "auto-events", "将简单事件还原为自动事件" },
			{ "using-stmt", "将 try/finally Dispose 还原为 using 语句" },
			{ "foreach-stmt", "将枚举器循环还原为 foreach" },
			{ "lock-stmt", "将 Monitor.Enter/Exit 还原为 lock 语句" },
			{ "switch-string", "将字符串比较还原为 switch" },
			{ "using-decl", "使用 using 声明（C# 8）" },
			{ "query-expr", "将 LINQ 方法调用还原为查询表达式" },
			{ "use-debug-syms", "从 PDB 符号文件读取局部变量和参数名" },
			{ "obj-inits", "还原对象/集合初始值设定项" },
			{ "xml-doc", "显示 XML 文档注释" },
			{ "inc-dec", "引入自增/自减运算符" },
			{ "make-assign-expr", "将赋值转换为赋值表达式" },
			{ "sort-custom-attrs", "排序自定义特性" },
			{ "nullable-ref-types", "反编译可空引用类型（C# 8）" },
			{ "string-interp", "将 string.Format 还原为字符串内插" },
			{ "local-funcs", "还原为本地函数" },
			{ "ranges", "还原为范围表达式（C# 8）" },
			{ "pattern-matching", "还原为模式匹配" },
			{ "switch-expr", "还原为 switch 表达式（C# 8）" },
			{ "file-scoped-ns", "使用文件级命名空间（C# 10）" },
			{ "utf8-literals", "还原为 UTF-8 字符串字面量（C# 11）" },
			{ "record-classes", "还原为 record 类（C# 9）" },
			{ "init-accessors", "还原为 init 访问器（C# 9）" },
			{ "dynamic", "还原为 dynamic" },
			{ "decimal-constants", "还原为 decimal 常量" },
			{ "remove-dead-code", "移除死代码" },
			{ "remove-dead-stores", "移除无效存储" },
			{ "always-braces", "始终为代码块添加大括号" },
		};

		public static readonly DecompilerSettings11 Instance = new DecompilerSettings11();

		public override bool Equals(object? obj) {
			if (obj is not DecompilerSettings11 other)
				return false;
			if (values.Count != other.values.Count)
				return false;
			foreach (var kv in values) {
				if (!other.values.TryGetValue(kv.Key, out bool value) || value != kv.Value)
					return false;
			}
			return true;
		}

		public override int GetHashCode() {
			int hash = 0x1D5B11;
			foreach (var kv in values.OrderBy(a => a.Key, StringComparer.Ordinal))
				hash = unchecked(hash * 31 + kv.Key.GetHashCode() * 17 + (kv.Value ? 1 : 0));
			return hash;
		}
	}
}
