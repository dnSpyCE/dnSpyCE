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
using System.Linq;
using System.Reflection;
using System.Text;
using dnlib.DotNet;
using dnSpy.Contracts.Decompiler;
using dnSpy.Contracts.Text;

namespace dnSpy.Decompiler.ILSpy11 {
	/// <summary>
	/// C# decompiler that uses the official ILSpy 11.2 decompiler engine. It's independent of the
	/// older in-repo ILSpy engine and can be selected as "C# (ILSpy 11)" in the language list.
	/// </summary>
	sealed class CsDecompiler11 : IDecompiler {
		public DecompilerSettingsBase Settings => DecompilerSettings11.Instance;
		static IReadOnlyDictionary<string, bool> OptionValues => DecompilerSettings11.Instance.OptionValues;
		public MetadataTextColorProvider MetadataTextColorProvider => CSharpMetadataTextColorProvider.Instance;

		public string ContentTypeString => ContentTypesInternal11.CSharpILSpy11;
		public string GenericNameUI => DecompilerConstants.GENERIC_NAMEUI_CSHARP;
		public string UniqueNameUI => "C# (ILSpy 11)";
		public double OrderUI => 10;
		public Guid GenericGuid => DecompilerConstants.LANGUAGE_CSHARP;
		public Guid UniqueGuid => new Guid("6D3C2B4F-9A1E-4E77-B0F2-2C8D5A7E4B11");
		public string FileExtension => ".cs";
		public string? ProjectFileExtension => null;

		public void WriteName(ITextColorWriter output, TypeDef type) {
			if (type is null)
				return;
			output.Write(MetadataTextColorProvider.GetColor(type), IdentifierEscaper.Escape(type.Name));
		}

		public void WriteName(ITextColorWriter output, PropertyDef property, bool? isIndexer) {
			if (property is null)
				return;
			output.Write(MetadataTextColorProvider.GetColor(property), IdentifierEscaper.Escape(property.Name));
		}

		public void WriteType(ITextColorWriter output, ITypeDefOrRef? type, bool includeNamespace, IHasCustomAttribute? customAttributeProvider = null) {
			if (type is null)
				return;
			string name = includeNamespace ? type.FullName : (string)type.Name;
			output.Write(MetadataTextColorProvider.GetColor((object)type), IdentifierEscaper.Escape(name));
		}

		public void WriteToolTip(ITextColorWriter output, IMemberRef member, IHasCustomAttribute? typeAttributes) {
			if (member is null)
				return;
			output.Write(MetadataTextColorProvider.GetColor(member), IdentifierEscaper.Escape(member.Name));
		}

		public void WriteToolTip(ITextColorWriter output, ISourceVariable variable) {
			if (variable is null)
				return;
			output.Write(BoxedTextColor.Parameter, IdentifierEscaper.Escape(variable.Name));
		}

		public void WriteNamespaceToolTip(ITextColorWriter output, string? @namespace) {
			output.Write(BoxedTextColor.Namespace, IdentifierEscaper.Escape(@namespace));
		}

		public void Write(ITextColorWriter output, IMemberRef member, FormatterOptions flags) {
			if (member is null)
				return;
			output.Write(MetadataTextColorProvider.GetColor(member), IdentifierEscaper.Escape(member.FullName));
		}

		public void WriteCommentBegin(IDecompilerOutput output, bool addSpace) =>
			output.Write(addSpace ? "// " : "//", BoxedTextColor.Comment);

		public void WriteCommentEnd(IDecompilerOutput output, bool addSpace) {
		}

		public bool ShowMember(IMemberRef member) => true;

		public bool CanDecompile(DecompilationType decompilationType) => false;

		public void Decompile(DecompilationType decompilationType, object data) {
		}

		public void Decompile(TypeDef type, IDecompilerOutput output, DecompilationContext ctx) {
			if (type is null)
				return;
			DecompileType(output, ctx, type);
		}

		public void Decompile(MethodDef method, IDecompilerOutput output, DecompilationContext ctx) {
			if (method is null || method.DeclaringType is null)
				return;
			DecompileMember(output, method.DeclaringType, method.MDToken.Raw);
		}

		public void Decompile(PropertyDef property, IDecompilerOutput output, DecompilationContext ctx) {
			if (property is null || property.DeclaringType is null)
				return;
			DecompileMember(output, property.DeclaringType, property.MDToken.Raw);
		}

		public void Decompile(FieldDef field, IDecompilerOutput output, DecompilationContext ctx) {
			if (field is null || field.DeclaringType is null)
				return;
			DecompileMember(output, field.DeclaringType, field.MDToken.Raw);
		}

		public void Decompile(EventDef ev, IDecompilerOutput output, DecompilationContext ctx) {
			if (ev is null || ev.DeclaringType is null)
				return;
			DecompileMember(output, ev.DeclaringType, ev.MDToken.Raw);
		}

		public void DecompileNamespace(string @namespace, IEnumerable<TypeDef> types, IDecompilerOutput output, DecompilationContext ctx) {
			if (types is null)
				return;
			DecompileTypes(output, ctx, types);
		}

		public void Decompile(AssemblyDef asm, IDecompilerOutput output, DecompilationContext ctx) {
			if (asm?.ManifestModule is null)
				return;
			Decompile(asm.ManifestModule, output, ctx);
		}

		public void Decompile(ModuleDef mod, IDecompilerOutput output, DecompilationContext ctx) {
			if (mod is null)
				return;
			DecompileTypes(output, ctx, mod.Types);
		}

		void DecompileMember(IDecompilerOutput output, TypeDef declaringType, uint memberToken) {
			try {
				using (var engine = ILSpy11Engine.Create(declaringType.Module, OptionValues))
					WriteCode(output, engine.DecompileMember(memberToken));
			}
			catch (Exception ex) {
				WriteError(output, declaringType, ex);
			}
		}

		void DecompileType(IDecompilerOutput output, DecompilationContext ctx, TypeDef type) {
			try {
				using (var engine = ILSpy11Engine.Create(type.Module, OptionValues))
					WriteCode(output, engine.DecompileType(type));
			}
			catch (Exception ex) {
				WriteError(output, type, ex);
			}
		}

		void DecompileTypes(IDecompilerOutput output, DecompilationContext ctx, IEnumerable<TypeDef> types) {
			bool wroteAny = false;
			foreach (var group in types.Where(t => t is not null && !t.IsGlobalModuleType).GroupBy(t => t.Module)) {
				try {
					using (var engine = ILSpy11Engine.Create(group.Key, OptionValues)) {
						foreach (var type in group) {
							if (ctx.CancellationToken.IsCancellationRequested)
								return;
							if (wroteAny)
								output.WriteLine();
							wroteAny = true;
							WriteCode(output, engine.DecompileType(type));
						}
					}
				}
				catch (Exception ex) {
					if (wroteAny)
						output.WriteLine();
					wroteAny = true;
					var first = group.FirstOrDefault();
					WriteError(output, first, ex);
				}
			}
		}

		static void WriteCode(IDecompilerOutput output, string? code) {
			if (code is null || code.Length == 0)
				return;
			output.Write(code, BoxedTextColor.Text);
			if (!EndsWithNewLine(code))
				output.WriteLine();
		}

		static bool EndsWithNewLine(string code) {
			if (code.Length == 0)
				return true;
			char c = code[code.Length - 1];
			return c == '\n' || c == '\r';
		}

		static void WriteError(IDecompilerOutput output, TypeDef? type, Exception ex) {
			output.Write("// ", BoxedTextColor.Comment);
			output.Write("ILSpy 11.2 failed to decompile ", BoxedTextColor.Comment);
			if (type is not null)
				output.Write(IdentifierEscaper.Escape(type.ReflectionFullName), BoxedTextColor.Comment);
			output.WriteLine();
			output.Write("// ", BoxedTextColor.Comment);
			output.Write(ex.GetType().Name + ": " + ex.Message.Replace('\r', ' ').Replace('\n', ' '), BoxedTextColor.Comment);
			output.WriteLine();
		}

		/// <summary>
		/// Extracts a single member declaration from the decompiled type source code. It's a best
		/// effort implementation; when the member can't be located the whole type source is returned.
		/// </summary>
		static class MemberExtractor {
			public static string Extract(string typeCode, string? memberName, string? typeName) {
				if (string.IsNullOrEmpty(typeCode) || string.IsNullOrEmpty(memberName))
					return typeCode;

				var lines = typeCode.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
				int startLine = FindStartLine(lines, memberName!, typeName);
				if (startLine < 0)
					return typeCode;

				while (startLine > 0) {
					string prev = lines[startLine - 1].TrimStart();
					if (prev.StartsWith("[", StringComparison.Ordinal) || prev.StartsWith("//", StringComparison.Ordinal))
						startLine--;
					else
						break;
				}

				int endLine = FindEndLine(lines, startLine);
				var sb = new StringBuilder();
				for (int i = startLine; i <= endLine && i < lines.Length; i++) {
					if (sb.Length > 0)
						sb.Append('\n');
					sb.Append(lines[i].TrimEnd());
				}
				return sb.ToString();
			}

			static int FindStartLine(string[] lines, string memberName, string? typeName) {
				for (int i = 0; i < lines.Length; i++) {
					string line = lines[i];
					if (!IsIdentifierOccurrence(line, memberName))
						continue;
					string trimmed = line.TrimStart();
					if (trimmed.StartsWith("//", StringComparison.Ordinal) ||
						trimmed.StartsWith("using ", StringComparison.Ordinal) ||
						trimmed.StartsWith("namespace ", StringComparison.Ordinal) ||
						trimmed.StartsWith("return ", StringComparison.Ordinal) ||
						trimmed.StartsWith("throw ", StringComparison.Ordinal))
						continue;
					if (typeName is not null && IsTypeDeclarationLine(line, typeName))
						continue;
					return i;
				}
				return -1;
			}

			static bool IsTypeDeclarationLine(string line, string typeName) {
				string name = typeName;
				int pos = name.LastIndexOfAny(new char[] { '.', '+' });
				if (pos >= 0)
					name = name.Substring(pos + 1);
				foreach (var keyword in typeDeclarationKeywords) {
					if (line.IndexOf(keyword + name, StringComparison.Ordinal) >= 0)
						return true;
				}
				return false;
			}
			static readonly string[] typeDeclarationKeywords = new string[] {
				"class ", "struct ", "interface ", "enum ", "delegate ", "record ",
			};

			static int FindEndLine(string[] lines, int startLine) {
				int depth = 0;
				bool sawBrace = false;
				for (int i = startLine; i < lines.Length; i++) {
					string line = lines[i];
					for (int j = 0; j < line.Length; j++) {
						char c = line[j];
						if (c == '{') {
							depth++;
							sawBrace = true;
						}
						else if (c == '}') {
							depth--;
							if (sawBrace && depth <= 0)
								return i;
						}
					}
					if (!sawBrace && line.TrimEnd().EndsWith(";", StringComparison.Ordinal))
						return i;
				}
				return startLine;
			}

			static bool IsIdentifierOccurrence(string line, string name) {
				int index = 0;
				while (index <= line.Length - name.Length) {
					index = line.IndexOf(name, index, StringComparison.Ordinal);
					if (index < 0)
						return false;
					int end = index + name.Length;
					bool leftOk = index == 0 || !IsIdentifierChar(line[index - 1]);
					bool rightOk = end >= line.Length || !IsIdentifierChar(line[end]);
					if (leftOk && rightOk)
						return true;
					index = end;
				}
				return false;
			}

			static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c == '_';
		}
	}
}
