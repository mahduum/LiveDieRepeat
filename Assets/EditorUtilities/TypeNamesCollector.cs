using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine.Assemblies;

namespace EditorUtilities
{
    /* Reflection helpers that list type names (e.g. for editor dropdowns). */
    public static class TypeNamesCollector
    {
        /* Unity 7 (CoreCLR) reloads scripts in collectible load contexts, so AppDomain.GetAssemblies() can also return
           already unloaded assemblies (warning UAC0005). CurrentAssemblies only returns the live ones. Types that fail to
           load are skipped instead of throwing ReflectionTypeLoadException for the whole assembly. */
        private static IEnumerable<Type> GetAllLoadedTypes()
        {
            foreach (var assembly in CurrentAssemblies.GetLoadedAssemblies())
            {
                Type[] types;
                try
                {
                    types = assembly.GetTypes();
                }
                catch (ReflectionTypeLoadException e)
                {
                    types = e.Types.Where(t => t != null).ToArray();
                }

                foreach (var type in types)
                {
                    yield return type;
                }
            }
        }

        public static string[] GetInterfaceImplementors(Type interfaceType, bool valueTypes = true, bool referenceTypes = true, bool allowAbstract = false)
        {
            return GetAllLoadedTypes()
                .Where(t => interfaceType.IsAssignableFrom(t)
                            && t != interfaceType
                            // previously `t.IsByRef == referenceTypes`: IsByRef means a "ref T" parameter type, not a class
                            && ((t.IsValueType && valueTypes) || (!t.IsValueType && referenceTypes))
                            && (!t.IsAbstract || allowAbstract))
                .Select(t => t.FullName)
                .ToArray();
        }

        public static string[] GetDerivedTypeNames(Type baseType, bool allowAbstract = false)
        {
            return GetAllLoadedTypes()
                // previously t.IsAssignableFrom(baseType), which finds base classes instead of derived ones
                .Where(t => baseType.IsAssignableFrom(t)
                            && t != baseType
                            && (!t.IsAbstract || allowAbstract))
                .Select(t => t.FullName)
                .ToArray();
        }

        //todo create example component class that will display tag property (property drawer)
        //todo create example component that will manage displaying and setting class type property (editor)
    }
}
