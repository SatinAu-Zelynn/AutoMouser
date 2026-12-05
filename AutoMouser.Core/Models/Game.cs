using System.Text.Json;
using System.Text.RegularExpressions;

namespace AutoMouser.Core.Models;

public sealed partial class Game : IEquatable<Game>
{
    public static readonly IReadOnlySet<long> SpecialGameIds = new HashSet<long> { 509663, 509672 };

    public long Id { get; }
    public string Name { get; }
    private string? _slug;

    public Game(long id, string name, string? slug = null)
    {
        Id = id;
        Name = name;
        _slug = slug;
    }

    public static Game FromJson(JsonElement data)
    {
        long id = data.GetProperty("id").ValueKind == JsonValueKind.Number
            ? data.GetProperty("id").GetInt64()
            : long.Parse(data.GetProperty("id").GetString()!);

        string name = data.TryGetProperty("displayName", out var dn) && dn.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(dn.GetString())
            ? dn.GetString()!
            : data.GetProperty("name").GetString()!;

        string? slug = data.TryGetProperty("slug", out var s) && s.ValueKind == JsonValueKind.String
            ? s.GetString()
            : null;

        return new Game(id, name, slug);
    }

    public string Slug
    {
        get
        {
            if (!string.IsNullOrEmpty(_slug))
                return _slug;
            var text = SingleQuoteRegex().Replace(Name.ToLowerInvariant(), "");
            text = NonAlphaNumRegex().Replace(text, "-").Trim('-');
            _slug = MultiDashRegex().Replace(text, "-");
            return _slug;
        }
    }

    public bool IsSpecial() => SpecialGameIds.Contains(Id);

    public override string ToString() => Name;
    public bool Equals(Game? other) => other is not null && Id == other.Id;
    public override bool Equals(object? obj) => obj is Game other && Equals(other);
    public override int GetHashCode() => Id.GetHashCode();

    [GeneratedRegex(@"'")]
    private static partial Regex SingleQuoteRegex();

    [GeneratedRegex(@"\W+")]
    private static partial Regex NonAlphaNumRegex();

    [GeneratedRegex(@"-{2,}")]
    private static partial Regex MultiDashRegex();
}
