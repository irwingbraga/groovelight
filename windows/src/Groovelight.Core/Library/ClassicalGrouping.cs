using System.Globalization;
using System.Text;

namespace Groovelight.Core.Library;

/// <summary>
/// Lists classical albums under their composers (the Mac's ClassicalGrouping). A classical record's artist tag names its
/// performers (a soloist, an orchestra, a conductor), different on every recording, so one composer's music ends up spread
/// over many "artists". The composer tag is what such albums share: albums found to be classical are listed by it, in
/// Composers, and leave Artists (their performers stay on the album pages and in search).
///
/// An album is classical when most of its songs have a classical genre ("Classical", "Clássica", "Baroque", "Opera"...,
/// whole words, so not "Classic Rock" or "Neoclassical Metal") and a real composer (not "Anonymous" or "Traditional"),
/// unless its artist also has music that is not classical (a band with one album tagged "Classical"). An album's override
/// decides instead, either way.
/// </summary>
public static class ClassicalGrouping
{
    /// <summary>How an album is listed, when chosen on its page (null: decided from its tags). Stored as "composer" or "artist".</summary>
    public enum Mode { Composer, Artist }

    public static string RawValue(Mode mode) => mode == Mode.Composer ? "composer" : "artist";

    public static Mode? ParseMode(string? value) => value switch
    {
        "composer" => Mode.Composer,
        "artist" => Mode.Artist,
        _ => null,
    };

    /// <summary>One song, as the grouping needs it. <paramref name="ArtistName"/>: the name Artists lists it under.</summary>
    public sealed record Song(long Id, string AlbumKey, string? Genre, string? Composer, string ArtistName);

    /// <summary>Genres (folded: lowercase, no accents) that make a song classical, in the languages tags come in.</summary>
    internal static readonly HashSet<string> Genres =
    [
        "classical", "classique", "clasica", "classica", "klassik", "klassisch", "klassieke muziek", "klassiek",
        "baroque", "barroco", "barocco", "barock", "barok", "opera", "operetta", "opereta", "choral", "choir", "coral",
        "chamber", "chamber music", "musica de camara", "musica da camera", "musique de chambre", "kammermusik",
        "orchestral", "symphony", "sinfonia", "concerto", "concertos", "musica de concerto", "musica erudita",
        "early music", "renaissance", "medieval", "romantic", "romanticism", "classicism", "classical period",
        "oratorio", "lieder", "art song", "sacred", "sacred music", "musica sacra", "musique sacree", "requiem", "mass",
        "minimalism", "impressionism", "neoclassicism", "modern classical", "contemporary classical", "avant-garde classical",
    ];

    /// <summary>Composer tags that are not a composer to list.</summary>
    internal static readonly HashSet<string> Placeholders =
    [
        "anonymous", "anon", "anon.", "anonyme", "anonimo", "anonym", "traditional", "trad", "trad.", "tradicional",
        "traditionnel", "tradizionale", "folk", "unknown", "unknown composer", "various", "various composers",
        "various artists", "[unknown]", "n/a", "-",
    ];

    /// <summary>Particles skipped when matching a short name to a full one ("Palestrina" to "Giovanni Pierluigi da Palestrina").</summary>
    private static readonly HashSet<string> Particles = ["da", "de", "di", "del", "della", "von", "van", "der", "den", "le", "la", "du", "y"];

    /// <summary>Whether a genre tag (possibly several, separated by ";", "/" or ",") names a classical genre.</summary>
    public static bool IsClassicalGenre(string? genre)
    {
        if (genre is null) return false;
        foreach (var part in genre.Split([';', '/', ',', '|'], StringSplitOptions.RemoveEmptyEntries))
        {
            var value = Fold(part);
            if (Genres.Contains(value)) return true;
            // "Western Classical", "Classical Piano", but not "Classical Crossover" (pop sung operatically).
            var words = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length > 1 && (words.Contains("classical") || words.Contains("classique")) && !words.Contains("crossover")) return true;
        }
        return false;
    }

    /// <summary>
    /// The composers a composer tag names, in order, as written ("Bach, Johann Sebastian" turned around), without placeholders.
    /// </summary>
    public static List<string> Composers(string? tag)
    {
        var result = new List<string>();
        if (tag is null) return result;
        foreach (var part in tag.Split([';', '/', '\0'], StringSplitOptions.RemoveEmptyEntries))
        {
            var name = string.Join(' ', part.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            var halves = name.Split(", ");
            if (halves.Length == 2 && halves[0].Length > 0 && halves[1].Length > 0 && !halves[1].Contains(" & ")) name = halves[1] + " " + halves[0];
            if (name.Length == 0 || Placeholders.Contains(Fold(name))) continue;
            result.Add(name);
        }
        return result;
    }

    /// <summary>The composer each song is listed under (songs not listed by composer are left out).</summary>
    public static Dictionary<long, string> Groups(IReadOnlyList<Song> songs, IReadOnlyDictionary<string, Mode>? overrides = null)
    {
        overrides ??= new Dictionary<string, Mode>();
        var albums = songs.GroupBy(song => song.AlbumKey).ToDictionary(group => group.Key, group => group.ToList());
        // Albums that would be classical from their tags (the artist rule aside).
        var classicalByTags = new HashSet<string>();
        foreach (var (key, tracks) in albums)
        {
            var classical = tracks.Count(track => IsClassicalGenre(track.Genre));
            if (classical * 2 > tracks.Count && tracks.Any(track => Composers(track.Composer).Count > 0)) classicalByTags.Add(key);
        }
        // Artists with music that is not classical keep all their albums.
        var otherMusic = new HashSet<string>();
        foreach (var (key, tracks) in albums)
        {
            if (classicalByTags.Contains(key)) continue;
            foreach (var track in tracks) otherMusic.Add(Fold(track.ArtistName));
        }
        var listed = new List<(long Id, string Name)>();
        foreach (var (key, tracks) in albums)
        {
            var classical = overrides.TryGetValue(key, out var mode)
                ? mode == Mode.Composer
                : classicalByTags.Contains(key) && !tracks.Any(track => otherMusic.Contains(Fold(track.ArtistName)));
            if (!classical) continue;
            foreach (var track in tracks)
            {
                if (Composers(track.Composer) is [var first, ..]) listed.Add((track.Id, first));
            }
        }
        var canonical = CanonicalNames(listed.Select(item => item.Name).ToList());
        var result = new Dictionary<long, string>();
        foreach (var (id, name) in listed) result.TryAdd(id, canonical.GetValueOrDefault(name, name));
        return result;
    }

    /// <summary>
    /// One spelling per composer: names that differ only in case or accents take the most used spelling, and a short form
    /// ("Vivaldi", "J.S. Bach") takes the one full name it fits ("Antonio Vivaldi", "Johann Sebastian Bach").
    /// </summary>
    internal static Dictionary<string, string> CanonicalNames(IReadOnlyList<string> names)
    {
        var counts = new Dictionary<string, Dictionary<string, int>>();
        foreach (var name in names)
        {
            var key = Fold(name);
            if (!counts.TryGetValue(key, out var variants)) counts[key] = variants = [];
            variants[name] = variants.GetValueOrDefault(name) + 1;
        }
        // The spelling chosen for each folded name: the most used, then one in mixed case (not "ANTONIO VIVALDI"), then the
        // longest, then the first alphabetically.
        static bool MixedCase(string name) => name != name.ToUpperInvariant() && name != name.ToLowerInvariant();
        var spelling = new Dictionary<string, string>();
        foreach (var (key, variants) in counts)
        {
            spelling[key] = variants.OrderByDescending(pair => pair.Value)
                                    .ThenByDescending(pair => MixedCase(pair.Key))
                                    .ThenByDescending(pair => pair.Key.Length)
                                    .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                                    .First().Key;
        }
        var keys = spelling.Keys.ToList();
        var target = new Dictionary<string, string>();
        foreach (var key in keys)
        {
            var candidates = keys.Where(other => other != key && Fits(key, other)).ToList();
            target[key] = candidates.Count == 1 ? candidates[0] : key;
        }
        var result = new Dictionary<string, string>();
        foreach (var name in names.Distinct())
        {
            var key = Fold(name);
            result[name] = spelling.GetValueOrDefault(target.GetValueOrDefault(key, key)) ?? name;
        }
        return result;
    }

    /// <summary>
    /// Whether <paramref name="shortName"/> is a shorter way of writing <paramref name="full"/>: the same last name, and its
    /// other words (or initials) found in order among the full name's.
    /// </summary>
    private static bool Fits(string shortName, string full)
    {
        var a = Words(shortName);
        var b = Words(full);
        if (a.Count == 0 || b.Count == 0) return false;
        if (!(b.Count > a.Count || (b.Count == a.Count && shortName.Length < full.Length)) || b[^1] != a[^1]) return false;
        var given = b.Take(b.Count - 1).Where(word => !Particles.Contains(word)).ToList();
        var index = 0;
        foreach (var word in a.Take(a.Count - 1).Where(word => !Particles.Contains(word)))
        {
            // "J.S." stands for two names.
            var parts = word.Contains('.') ? word.Split('.', StringSplitOptions.RemoveEmptyEntries) : [word];
            foreach (var part in parts)
            {
                var match = given.FindIndex(index, candidate => part.Length == 1 ? candidate.StartsWith(part, StringComparison.Ordinal) : candidate == part);
                if (match < 0) return false;
                index = match + 1;
            }
        }
        return true;
    }

    private static List<string> Words(string name) =>
        name.Split([' ', '\t', '\n', '-'], StringSplitOptions.RemoveEmptyEntries)
            // "J.S." stays one word (split above); "J." becomes "j".
            .Select(word => word.EndsWith('.') && word.Length == 2 ? word[..1] : word).ToList();

    /// <summary>Lowercase, without accents or width differences, trimmed (Swift's caseInsensitive and diacriticInsensitive folding).</summary>
    internal static string Fold(string value)
    {
        var decomposed = value.Normalize(NormalizationForm.FormKD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark) builder.Append(character);
        }
        return builder.ToString().Normalize(NormalizationForm.FormC).ToLowerInvariant().Trim();
    }
}
