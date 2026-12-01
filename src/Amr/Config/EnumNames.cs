using System.Reflection;
using System.Text.Json.Serialization;

namespace Amr.Config;

/// <summary>
/// Maps enum members to the kebab-case names used on the command line and in config files,
/// so both surfaces share one source of truth (<see cref="JsonStringEnumMemberNameAttribute"/>).
/// </summary>
public static class EnumNames<T> where T : struct, Enum
{
    private static readonly (T Value, string Name)[] Map = typeof(T)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => ((T)f.GetValue(null)!, f.GetCustomAttribute<JsonStringEnumMemberNameAttribute>()?.Name ?? f.Name.ToLowerInvariant()))
        .ToArray();

    public static IReadOnlyList<string> All { get; } = Map.Select(m => m.Name).ToArray();

    public static string ToName(T value) => Map.First(m => EqualityComparer<T>.Default.Equals(m.Value, value)).Name;

    public static bool TryParse(string? text, out T value)
    {
        foreach (var (v, name) in Map)
        {
            if (string.Equals(name, text, StringComparison.OrdinalIgnoreCase))
            {
                value = v;
                return true;
            }
        }

        value = default;
        return false;
    }
}
