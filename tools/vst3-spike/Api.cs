using System.Reflection;

static class Api
{
    /// <summary>Prints an assembly's public surface (types, constructors, methods, properties).</summary>
    public static void Print(Assembly assembly)
    {
        foreach (var type in assembly.GetExportedTypes().OrderBy(t => t.FullName))
        {
            Console.WriteLine($"{(type.IsEnum ? "enum" : type.IsInterface ? "interface" : "class")} {type.FullName}");
            if (type.IsEnum) { Console.WriteLine("    " + string.Join(", ", Enum.GetNames(type))); continue; }
            foreach (var c in type.GetConstructors()) Console.WriteLine($"    ctor({Params(c)})");
            foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).Where(m => !m.IsSpecialName))
                Console.WriteLine($"    {(m.IsStatic ? "static " : "")}{m.ReturnType.Name} {m.Name}({Params(m)})");
            foreach (var p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                Console.WriteLine($"    prop {p.PropertyType.Name} {p.Name}");
            foreach (var f in type.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                Console.WriteLine($"    field {f.FieldType.Name} {f.Name}");
        }
    }

    private static string Params(MethodBase m) => string.Join(", ", m.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}"));
}
