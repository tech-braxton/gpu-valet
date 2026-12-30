using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace GpuValet.Core;

/// <summary>Strict reading of our own files. Any surprise is an InvalidDataException, and then nothing of the file is used.</summary>
internal sealed class JsonObject
{
    private const int MaxLength = 256 * 1024;
    private readonly IDictionary<string, object?> _values;
    private JsonObject(IDictionary<string, object?> values) => _values = values;

    public static JsonObject Parse(string text)
    {
        object? parsed;
        try { parsed = new JavaScriptSerializer { MaxJsonLength = MaxLength, RecursionLimit = 8 }.DeserializeObject(text); }
        catch (Exception e) when (e is not OutOfMemoryException) { throw Bad("not JSON"); }      // the parser throws whatever it runs into, such as a FormatException
        return new JsonObject(parsed as IDictionary<string, object?> ?? throw Bad("not an object"));
    }

    public static string Write(IDictionary<string, object?> values) => new JavaScriptSerializer { MaxJsonLength = MaxLength, RecursionLimit = 8 }.Serialize(values);

    public bool Has(string name) => _values.TryGetValue(name, out var v) && v != null;
    public int Int(string name) => Get(name) is int i ? i : throw Bad(name);
    public bool Bool(string name) => Get(name) is bool b ? b : throw Bad(name);
    public string Text(string name) => Get(name) as string ?? throw Bad(name);
    public double? OptionalNumber(string name) => !Has(name) ? null : Get(name) switch
    {
        int i => i,
        long l => l,
        decimal m => (double)m,
        double d when !double.IsNaN(d) && !double.IsInfinity(d) => d,
        _ => throw Bad(name),
    };
    public DateTime Time(string name) =>
        DateTime.TryParseExact(Text(name), "o", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t.ToUniversalTime() : throw Bad(name);
    public T Enum<T>(string name) where T : struct, Enum
    {
        var text = Text(name);
        return System.Enum.GetNames(typeof(T)).Contains(text, StringComparer.Ordinal) && System.Enum.TryParse(text, out T value) ? value : throw Bad(name);
    }
    public IReadOnlyList<JsonObject> Objects(string name) =>
        Items(name).Select(i => new JsonObject(i as IDictionary<string, object?> ?? throw Bad(name))).ToList();
    public IReadOnlyList<string> Texts(string name) => Items(name).Select(i => i as string ?? throw Bad(name)).ToList();

    private IEnumerable<object?> Items(string name) =>
        Get(name) is IEnumerable items and not string and not IDictionary<string, object?> ? items.Cast<object?>() : throw Bad(name);
    private object Get(string name) => _values.TryGetValue(name, out var v) && v != null ? v : throw Bad(name);
    public static InvalidDataException Bad(string what) => new("saved file: " + what);
}
