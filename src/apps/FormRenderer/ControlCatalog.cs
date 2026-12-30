using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Windows.Forms;

namespace Unison.FormRenderer;

internal static class ControlCatalog
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    internal static string Kind(Type type) =>
        typeof(Form).IsAssignableFrom(type) ? "form"
        : typeof(UserControl).IsAssignableFrom(type) ? "userControl"
        : "control";

    private static bool Supported(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type.IsEnum
            || type.IsPrimitive && type != typeof(IntPtr) && type != typeof(UIntPtr)
            || type == typeof(string)
            || type == typeof(decimal)
            || type == typeof(Guid)
            || type == typeof(DateTime)
            || type == typeof(TimeSpan)
            || type == typeof(System.Drawing.Color);
    }

    internal static void DiscoverToFile(Assembly assembly, string? name, string path)
    {
        List<string> errors = [];
        IEnumerable<Type> types;
        if (name != null)
            types = [assembly.GetType(name, true)!];
        else
        {
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types.OfType<Type>();
                errors.AddRange(ex.LoaderExceptions.OfType<Exception>().Select(e => e.Message).Distinct());
            }
        }
        using var buffer = new MemoryStream(8192);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteStartArray("controls");
            int count = 0;
            foreach (var type in types.OrderBy(t => t.FullName, StringComparer.Ordinal))
            {
                if (!typeof(Control).IsAssignableFrom(type) || type.IsAbstract || type.ContainsGenericParameters)
                    continue;
                try
                {
                    var constructors = type.GetConstructors(Instance);
                    bool parameterless = false;
                    for (int i = 0; i < constructors.Length; i++)
                        if (constructors[i].GetParameters().Length == 0)
                        {
                            parameterless = true;
                            break;
                        }
                    bool hasInit = type.GetMethod(
                        "InitializeComponent",
                        Instance | BindingFlags.DeclaredOnly,
                        null,
                        Type.EmptyTypes,
                        null
                    ) != null;
                    PropertyDescriptor[]? props = name == null
                        ? null
                        : TypeDescriptor
                            .GetProperties(type)
                            .Cast<PropertyDescriptor>()
                            .Where(p => !p.IsReadOnly && p.Converter.CanConvertFrom(typeof(string)))
                            .OrderBy(p => p.Name, StringComparer.Ordinal)
                            .ToArray();

                    w.WriteStartObject();
                    w.WriteString("type", type.FullName);
                    w.WriteString("kind", Kind(type));
                    w.WriteBoolean("parameterless", parameterless);
                    w.WriteBoolean("hasInitializeComponent", hasInit);
                    w.WriteStartArray("constructors");
                    for (int i = 0; i < constructors.Length; i++)
                    {
                        var c = constructors[i];
                        w.WriteStartObject();
                        w.WriteBoolean("isPublic", c.IsPublic);
                        w.WriteStartArray("parameters");
                        foreach (var p in c.GetParameters())
                        {
                            w.WriteStartObject();
                            w.WriteString("name", p.Name);
                            w.WriteString("type", p.ParameterType.FullName);
                            w.WriteBoolean("optional", p.HasDefaultValue);
                            w.WriteBoolean("supported", Supported(p.ParameterType));
                            w.WriteEndObject();
                        }
                        w.WriteEndArray();
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                    if (props == null)
                        w.WriteNull("properties");
                    else
                    {
                        w.WriteStartArray("properties");
                        for (int i = 0; i < props.Length; i++)
                        {
                            var p = props[i];
                            w.WriteStartObject();
                            w.WriteString("name", p.Name);
                            w.WriteString("type", p.PropertyType.FullName);
                            if (p.PropertyType.IsEnum)
                            {
                                w.WriteStartArray("choices");
                                foreach (var choice in Enum.GetNames(p.PropertyType))
                                    w.WriteStringValue(choice);
                                w.WriteEndArray();
                            }
                            else
                                w.WriteNull("choices");
                            w.WriteEndObject();
                        }
                        w.WriteEndArray();
                    }
                    w.WriteEndObject();
                    count++;
                }
                catch (Exception ex)
                {
                    errors.Add($"{type.FullName}: {ex.Message}");
                }
            }
            if (name != null && count == 0 && errors.Count == 0)
                throw new NotSupportedException($"{name} is not a concrete WinForms Control.");
            w.WriteEndArray();
            w.WriteStartArray("loaderErrors");
            for (int i = 0; i < errors.Count; i++)
                w.WriteStringValue(errors[i]);
            w.WriteEndArray();
            w.WriteEndObject();
        }
        using var fs = File.Create(path);
        fs.Write(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    internal static Control Create(Type type, IEnumerable<string> arguments)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var argument in arguments)
        {
            int split = argument.IndexOf('=');
            values.Add(argument.Substring(0, split), argument.Substring(split + 1));
        }
        var matches = type.GetConstructors(Instance)
            .Where(c =>
            {
                var parameters = c.GetParameters();
                return parameters.Count(p => p.Name != null && values.ContainsKey(p.Name)) == values.Count
                    && parameters.All(p => p.Name != null && values.ContainsKey(p.Name) ? Supported(p.ParameterType) : p.HasDefaultValue);
            })
            .OrderBy(c => c.GetParameters().Length)
            .ToArray();
        if (matches.Length == 0 || matches.Length > 1 && matches[0].GetParameters().Length == matches[1].GetParameters().Length)
            throw new ArgumentException($"No unique constructor for {type} with these argument names. Check --describe {type}.");
        var args = matches[0]
            .GetParameters()
            .Select(p =>
            {
                if (p.Name == null || !values.TryGetValue(p.Name, out var value))
                    return p.DefaultValue;
                return TypeDescriptor.GetConverter(p.ParameterType).ConvertFrom(null, CultureInfo.InvariantCulture, value);
            })
            .ToArray();
        return (Control)matches[0].Invoke(args);
    }
}
