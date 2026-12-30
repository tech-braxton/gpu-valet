using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Web.Script.Serialization;

namespace GpuValet.Contracts;

/// <summary>A message broke the contract. The text is for logs, not for users.</summary>
public sealed class ProtocolException : Exception
{
    public ProtocolException(string message, Refusal refusal = Refusal.BadRequest) : base(message) => Refusal = refusal;
    public Refusal Refusal { get; }
}

/// <summary>
/// One JSON object with typed, strict access. Nothing here creates objects of a type that the sender names.
/// </summary>
public sealed class Fields
{
    private const int MaxDepth = 8;
    private readonly IDictionary<string, object?> _values;

    public Fields() => _values = new Dictionary<string, object?>(StringComparer.Ordinal);
    private Fields(IDictionary<string, object?> values) => _values = values;

    public static Fields Parse(string json)
    {
        object? parsed;
        try { parsed = Serializer().DeserializeObject(json); }
        catch (Exception e) when (e is not OutOfMemoryException) { throw new ProtocolException("not valid JSON"); }      // the parser throws whatever it runs into, such as a FormatException
        return new Fields(parsed as IDictionary<string, object?> ?? throw new ProtocolException("not a JSON object"));
    }

    public string ToJson()
    {
        var s = Serializer();
        s.MaxJsonLength = int.MaxValue;      // Frame checks the size, in bytes
        return s.Serialize(_values);
    }

    private static JavaScriptSerializer Serializer() => new() { MaxJsonLength = Frame.MaxBytes, RecursionLimit = MaxDepth };

    /// <summary>Refuses any name that is not listed.</summary>
    public void AllowOnly(params string[] names)
    {
        foreach (var key in _values.Keys)
            if (!names.Contains(key, StringComparer.Ordinal)) throw new ProtocolException("unknown field");
    }

    public bool Has(string name) => _values.TryGetValue(name, out var v) && v != null;

    /// <summary>Null is left out.</summary>
    public Fields Set(string name, object? value)
    {
        switch (value)
        {
            case null: return this;
            case Enum e: _values[name] = e.ToString(); break;
            case DateTime t: _values[name] = t.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture); break;
            case Fields f: _values[name] = f._values; break;
            case IEnumerable<Fields> list: _values[name] = list.Select(f => f._values).ToArray(); break;
            default: _values[name] = value; break;
        }
        return this;
    }

    public int Int(string name) => OptionalInt(name) ?? throw Missing(name);
    public int? OptionalInt(string name) => !Has(name) ? null : _values[name] is int i ? i : throw Wrong(name);

    public double? OptionalNumber(string name) => !Has(name) ? null : _values[name] switch
    {
        int i => i,
        long l => l,
        decimal m => (double)m,
        double d => d,
        _ => throw Wrong(name),
    };

    public bool Bool(string name) => Has(name) && (_values[name] is bool b ? b : throw Wrong(name));

    public string Text(string name) => OptionalText(name) ?? throw Missing(name);
    public string? OptionalText(string name) => !Has(name) ? null : _values[name] as string ?? throw Wrong(name);

    public DateTime? OptionalTime(string name)
    {
        var text = OptionalText(name);
        if (text == null) return null;
        return DateTime.TryParseExact(text, "o", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t)
            ? t.ToUniversalTime() : throw Wrong(name);
    }

    /// <summary>Only an exact name counts: Enum.TryParse alone would also accept numbers and lists.</summary>
    public T Enum<T>(string name) where T : struct, Enum => TryEnum<T>(Text(name), out var v) ? v : throw Wrong(name);
    public T EnumOr<T>(string name, T fallback) where T : struct, Enum => Has(name) ? Enum<T>(name) : fallback;

    internal static bool TryEnum<T>(string text, out T value) where T : struct, Enum
    {
        value = default;
        return System.Enum.GetNames(typeof(T)).Contains(text, StringComparer.Ordinal) && System.Enum.TryParse(text, out value);
    }

    public Fields? OptionalObject(string name) =>
        !Has(name) ? null : new Fields(_values[name] as IDictionary<string, object?> ?? throw Wrong(name));

    public IReadOnlyList<Fields> List(string name)
    {
        if (!Has(name)) return Array.Empty<Fields>();
        if (_values[name] is not IEnumerable items || _values[name] is string or IDictionary<string, object?>) throw Wrong(name);
        return items.Cast<object?>().Select(i => new Fields(i as IDictionary<string, object?> ?? throw Wrong(name))).ToList();
    }

    private static ProtocolException Missing(string name) => new($"field {name} is missing");
    private static ProtocolException Wrong(string name) => new($"field {name} has the wrong type or value");
}
