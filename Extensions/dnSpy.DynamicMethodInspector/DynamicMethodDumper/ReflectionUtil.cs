using System;
using System.Collections;
using System.Reflection;

namespace DynamicMethodInspector
{
    /// <summary>
    /// 跨运行时（.NET Framework 用 m_ 前缀，.NET Core/5+ 有时改用 _ 前缀）的反射工具。
    ///
    /// Cross-runtime reflection helpers.
    ///
    /// IMPORTANT DESIGN NOTE (changed in v1.2):
    /// Looking BCL internals up by field *name* is fragile — the exact names differ between
    /// .NET Framework, .NET Core and .NET 5..10, and a single wrong guess silently degrades into
    /// "field not found -> null -> swallowed exception". Wherever the field we want has a
    /// distinctive *type* (RuntimeMethodHandle, RuntimeFieldHandle, RuntimeTypeHandle, ...) we now
    /// look it up BY TYPE and treat names only as a tie-breaker when several fields share a type.
    /// That is version-proof: the runtime can rename m_methodHandle to whatever it likes, the field
    /// is still the only RuntimeMethodHandle on the object.
    /// </summary>
    internal static class ReflectionUtil
    {
        private const BindingFlags AnyInstance =
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        /// <summary>Find a FieldInfo by any of the candidate names, searching base types too.</summary>
        public static FieldInfo GetField(Type type, params string[] names)
        {
            for (Type t = type; t != null; t = t.BaseType)
            {
                foreach (string n in names)
                {
                    FieldInfo fi = t.GetField(n, AnyInstance);
                    if (fi != null)
                        return fi;
                }
            }
            return null;
        }

        /// <summary>Read an instance field value by any of the candidate names.</summary>
        public static object GetFieldValue(object obj, params string[] names)
        {
            if (obj == null)
                return null;
            FieldInfo fi = GetField(obj.GetType(), names);
            return fi == null ? null : fi.GetValue(obj);
        }

        /// <summary>
        /// Read a field that is expected to be named "m_xxx" (Framework) / "_xxx" (Core) / "xxx".
        /// Pass the bare stem ("code", "scope", ...) and all variants are tried automatically.
        /// </summary>
        public static object GetStemField(object obj, string stem)
        {
            return GetFieldValue(obj, "m_" + stem, "_" + stem, stem);
        }

        public static FieldInfo GetStemFieldInfo(Type type, string stem)
        {
            return GetField(type, "m_" + stem, "_" + stem, stem);
        }

        // ------------------------------------------------------------------------------------
        // Type-directed field access — the robust path.
        // ------------------------------------------------------------------------------------

        /// <summary>
        /// Find the (single) instance field whose declared type is exactly <paramref name="fieldType"/>.
        /// If more than one candidate exists, <paramref name="nameStemHints"/> disambiguates; if the
        /// hints don't match either, the first candidate wins (declaration order, most-derived type
        /// first). Returns null when there is no field of that type anywhere in the hierarchy.
        /// </summary>
        public static FieldInfo GetFieldOfType(Type type, Type fieldType, params string[] nameStemHints)
        {
            FieldInfo first = null;
            int found = 0;

            for (Type t = type; t != null; t = t.BaseType)
            {
                foreach (FieldInfo fi in t.GetFields(AnyInstance))
                {
                    if (fi.FieldType != fieldType)
                        continue;
                    found++;
                    if (first == null)
                        first = fi;
                    if (nameStemHints != null && NameMatchesAnyStem(fi.Name, nameStemHints))
                        return fi;
                }
            }
            return found == 0 ? null : first;
        }

        /// <summary>Read the value of the field located by <see cref="GetFieldOfType"/>.</summary>
        public static object GetValueOfType(object obj, Type fieldType, params string[] nameStemHints)
        {
            if (obj == null)
                return null;
            FieldInfo fi = GetFieldOfType(obj.GetType(), fieldType, nameStemHints);
            return fi == null ? null : fi.GetValue(obj);
        }

        /// <summary>
        /// Read the value of the first instance field whose declared type is assignable to
        /// <paramref name="baseType"/> (e.g. MethodBase, to catch RuntimeMethodInfo fields).
        /// </summary>
        public static object GetValueAssignableTo(object obj, Type baseType, params string[] nameStemHints)
        {
            if (obj == null)
                return null;

            FieldInfo first = null;
            for (Type t = obj.GetType(); t != null; t = t.BaseType)
            {
                foreach (FieldInfo fi in t.GetFields(AnyInstance))
                {
                    if (!baseType.IsAssignableFrom(fi.FieldType))
                        continue;
                    if (first == null)
                        first = fi;
                    if (nameStemHints != null && NameMatchesAnyStem(fi.Name, nameStemHints))
                        return fi.GetValue(obj);
                }
            }
            return first == null ? null : first.GetValue(obj);
        }

        /// <summary>
        /// Read every instance field value whose runtime value is non-null and whose declared type
        /// is assignable to <paramref name="baseType"/>. Used where a class holds two mutually
        /// exclusive fields (VarArgMethod.m_method / m_dynamicMethod) and we must try both.
        /// </summary>
        public static object[] GetAllValuesAssignableTo(object obj, Type baseType)
        {
            if (obj == null)
                return new object[0];

            var list = new System.Collections.Generic.List<object>();
            for (Type t = obj.GetType(); t != null; t = t.BaseType)
            {
                foreach (FieldInfo fi in t.GetFields(AnyInstance))
                {
                    if (!baseType.IsAssignableFrom(fi.FieldType))
                        continue;
                    object v = fi.GetValue(obj);
                    if (v != null)
                        list.Add(v);
                }
            }
            return list.ToArray();
        }

        /// <summary>"m_methodHandle", "_methodHandle" and "methodHandle" all match stem "methodHandle".</summary>
        private static bool NameMatchesAnyStem(string fieldName, string[] stems)
        {
            foreach (string stem in stems)
            {
                if (string.IsNullOrEmpty(stem))
                    continue;
                if (string.Equals(fieldName, stem, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(fieldName, "m_" + stem, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(fieldName, "_" + stem, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        // ------------------------------------------------------------------------------------

        /// <summary>Invoke an instance method by name (first arity match).</summary>
        public static object InvokeMethod(object obj, string name, params object[] args)
        {
            if (obj == null)
                return null;
            for (Type t = obj.GetType(); t != null; t = t.BaseType)
            {
                MethodInfo mi = t.GetMethod(name, AnyInstance);
                if (mi != null)
                    return mi.Invoke(obj, args);
            }
            return null;
        }

        /// <summary>True if <paramref name="obj"/>'s runtime type is (or derives from) the given full name.</summary>
        public static bool IsType(object obj, string fullName)
        {
            if (obj == null)
                return false;
            for (Type t = obj.GetType(); t != null; t = t.BaseType)
            {
                if (t.FullName == fullName)
                    return true;
            }
            return false;
        }

        /// <summary>True if the runtime type's simple name matches (handles internal BCL types).</summary>
        public static bool TypeNameIs(object obj, string simpleName)
        {
            return obj != null && obj.GetType().Name == simpleName;
        }

        /// <summary>True if the object implements an interface whose simple name matches.</summary>
        public static bool ImplementsInterface(object obj, string simpleInterfaceName)
        {
            if (obj == null)
                return false;
            foreach (Type i in obj.GetType().GetInterfaces())
            {
                if (i.Name == simpleInterfaceName)
                    return true;
            }
            return false;
        }

        /// <summary>Coerce any list-like object (ArrayList in Framework, List&lt;object&gt; in Core) to IList.</summary>
        public static IList AsList(object listLike)
        {
            return listLike as IList;
        }
    }
}
