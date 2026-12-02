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
using dnlib.DotNet;
using dnSpy.Contracts.Decompiler;
using dnSpy.Contracts.Text;

namespace dnSpy.Decompiler.ILSpy11 {
	/// <summary>
	/// IL view backed by ILSpy 11.2's <c>ReflectionDisassembler</c>, loaded in the same isolated
	/// load context as the C# decompiler.
	/// </summary>
	sealed class ILDecompiler11 : IDecompiler {
		public DecompilerSettingsBase Settings => ILDecompilerSettings11.Instance;
		public MetadataTextColorProvider MetadataTextColorProvider => CSharpMetadataTextColorProvider.Instance;

		public string ContentTypeString => ContentTypesInternal11.ILILSpy11;
		public string GenericNameUI => DecompilerConstants.GENERIC_NAMEUI_IL;
		public string UniqueNameUI => "IL (ILSpy 11)";
		public double OrderUI => 11;
		public Guid GenericGuid => DecompilerConstants.LANGUAGE_IL;
		public Guid UniqueGuid => new Guid("6D3C2B4F-9A1E-4E77-B0F2-2C8D5A7E4B12");
		public string FileExtension => ".il";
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
			try {
				using (var engine = ILSpy11Engine.Create(type.Module, ILDecompilerSettings11.Instance.OptionValues))
					WriteCode(output, engine.DisassembleType(type));
			}
			catch (Exception ex) {
				WriteError(output, type, ex);
			}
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
				using (var engine = ILSpy11Engine.Create(declaringType.Module, ILDecompilerSettings11.Instance.OptionValues))
					WriteCode(output, engine.DisassembleMember(declaringType, memberToken));
			}
			catch (Exception ex) {
				WriteError(output, declaringType, ex);
			}
		}

		void DecompileTypes(IDecompilerOutput output, DecompilationContext ctx, IEnumerable<TypeDef> types) {
			bool wroteAny = false;
			foreach (var group in types.Where(t => t is not null && !t.IsGlobalModuleType).GroupBy(t => t.Module)) {
				try {
					using (var engine = ILSpy11Engine.Create(group.Key, ILDecompilerSettings11.Instance.OptionValues)) {
						foreach (var type in group) {
							if (ctx.CancellationToken.IsCancellationRequested)
								return;
							if (wroteAny)
								output.WriteLine();
							wroteAny = true;
							WriteCode(output, engine.DisassembleType(type));
						}
					}
				}
				catch (Exception ex) {
					if (wroteAny)
						output.WriteLine();
					wroteAny = true;
					WriteError(output, group.FirstOrDefault(), ex);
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
			output.Write("ILSpy 11.2 failed to disassemble ", BoxedTextColor.Comment);
			if (type is not null)
				output.Write(IdentifierEscaper.Escape(type.ReflectionFullName), BoxedTextColor.Comment);
			output.WriteLine();
			output.Write("// ", BoxedTextColor.Comment);
			output.Write(ex.GetType().Name + ": " + ex.Message.Replace('\r', ' ').Replace('\n', ' '), BoxedTextColor.Comment);
			output.WriteLine();
		}
	}
}
