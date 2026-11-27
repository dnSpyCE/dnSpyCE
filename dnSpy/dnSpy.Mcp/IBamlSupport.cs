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

namespace dnSpy.Mcp {
	/// <summary>
	/// BAML/XAML support. Implemented by the GUI extension with MEF; the stdio server loads
	/// <c>dnSpy.BamlDecompiler.x</c> through reflection.
	/// </summary>
	public interface IBamlSupport {
		string ListBamlResources(LoadedAssembly assembly);
		string DecompileBaml(LoadedAssembly assembly, string resourceName);
	}
}
