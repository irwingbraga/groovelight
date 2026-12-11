using Groovelight.Core.Devices;
using Groovelight.Core.Library;

namespace Groovelight.Tests;

/// <summary>Classical albums listed by composer (the Mac's ClassicalGroupingTests).</summary>
public class ClassicalGroupingTests
{
    private static Track Song(long rootId, string title, string artist, string album, int number, string genre, string? composer)
    {
        var track = TestLibrary.MakeTrack(rootId, title, artist, album, number);
        track.Genre = genre;
        track.Composer = composer;
        return track;
    }

    [Fact]
    public void ClassicalGenresAreWholeWords()
    {
        foreach (var genre in new[] { "Classical", "Clássica", "Baroque", "Música de concerto", "Opera", "Western Classical", "Rock; Classical", "Kammermusik" })
            Assert.True(ClassicalGrouping.IsClassicalGenre(genre), genre);
        foreach (var genre in new[] { "Classic Rock", "Neoclassical Metal", "Classical Crossover", "Symphonic Metal", "Progressive Rock;Classic Rock", null })
            Assert.False(ClassicalGrouping.IsClassicalGenre(genre), genre ?? "null");
    }

    [Fact]
    public void ComposerTagsAreReadAsNames()
    {
        Assert.Equal(["Johann Sebastian Bach"], ClassicalGrouping.Composers("Bach, Johann Sebastian"));
        Assert.Equal(["Antonio Vivaldi", "Georg Friedrich Händel"], ClassicalGrouping.Composers("Antonio Vivaldi; Georg Friedrich Händel"));
        Assert.Empty(ClassicalGrouping.Composers("Anonyme"));
        Assert.Empty(ClassicalGrouping.Composers("Traditional"));
        Assert.Empty(ClassicalGrouping.Composers(null));
    }

    [Fact]
    public void ShortNamesJoinTheFullName()
    {
        var names = ClassicalGrouping.CanonicalNames(["Antonio Vivaldi", "Vivaldi", "Palestrina", "Giovanni Pierluigi da Palestrina",
                                                      "J.S. Bach", "Johann Sebastian Bach", "C.P.E. Bach", "Carl Philipp Emanuel Bach",
                                                      "Bach", "ANTONIO VIVALDI"]);
        Assert.Equal("Antonio Vivaldi", names["Vivaldi"]);
        Assert.Equal("Antonio Vivaldi", names["ANTONIO VIVALDI"]);
        Assert.Equal("Giovanni Pierluigi da Palestrina", names["Palestrina"]);
        Assert.Equal("Johann Sebastian Bach", names["J.S. Bach"]);
        Assert.Equal("Carl Philipp Emanuel Bach", names["C.P.E. Bach"]);
        // Two Bachs: a bare "Bach" could be either, so it stays as it is.
        Assert.Equal("Bach", names["Bach"]);
    }

    /// <summary>Patterns from a real library: one composer's albums under a different performer each time.</summary>
    [Fact]
    public void ClassicalAlbumsAreListedByComposer()
    {
        long id = 0;
        List<ClassicalGrouping.Song> Album(string key, string genre, string? composer, string artist) =>
            Enumerable.Range(0, 2).Select(_ => new ClassicalGrouping.Song(++id, key, genre, composer, artist)).ToList();
        var podger = Album("podger", "Clássica", "Antonio Vivaldi", "Rachel Podger");
        var savall = Album("savall", "Baroque", "Antonio Vivaldi", "Jordi Savall");
        var niquet = Album("niquet", "Classical", "Vivaldi", "Vivaldi; Le Concert Spirituel, Hervé Niquet");
        var sixteen = Album("sixteen", "Clássica", "Traditional", "The Sixteen and Harry Christophers");
        var evanescenceClassical = Album("ev1", "Classical", "Amy Lee", "Evanescence");
        var evanescenceRock = Album("ev2", "Rock", "Amy Lee", "Evanescence");
        var rush = Album("rush", "Progressive Rock;Classic Rock", "Geddy Lee;Alex Lifeson", "Rush");
        var all = podger.Concat(savall).Concat(niquet).Concat(sixteen).Concat(evanescenceClassical).Concat(evanescenceRock).Concat(rush).ToList();
        var groups = ClassicalGrouping.Groups(all);

        foreach (var song in podger.Concat(savall).Concat(niquet)) Assert.Equal("Antonio Vivaldi", groups.GetValueOrDefault(song.Id));
        // No composer to list it under, an artist with other music, and a rock genre: left under their artists.
        foreach (var song in sixteen.Concat(evanescenceClassical).Concat(evanescenceRock).Concat(rush)) Assert.False(groups.ContainsKey(song.Id));

        // Overrides, either way.
        var moved = ClassicalGrouping.Groups(all, new Dictionary<string, ClassicalGrouping.Mode>
        {
            ["ev1"] = ClassicalGrouping.Mode.Composer, ["podger"] = ClassicalGrouping.Mode.Artist,
        });
        foreach (var song in evanescenceClassical) Assert.Equal("Amy Lee", moved.GetValueOrDefault(song.Id));
        foreach (var song in podger) Assert.False(moved.ContainsKey(song.Id));
    }

    [Fact]
    public void RecitalsAreUnderEachComposer()
    {
        var groups = ClassicalGrouping.Groups([
            new(1, "arias", "Opera", "Georg Friedrich Händel", "Cecilia Bartoli"),
            new(2, "arias", "Opera", "Antonio Vivaldi", "Cecilia Bartoli"),
            new(3, "arias", "Opera", "Anonymous", "Cecilia Bartoli"),
        ]);
        Assert.Equal("Georg Friedrich Händel", groups[1]);
        Assert.Equal("Antonio Vivaldi", groups[2]);
        Assert.False(groups.ContainsKey(3));
    }

    [Fact]
    public void LibraryListsComposersApartFromArtists()
    {
        using var database = LibraryDatabase.InMemory();
        var root = database.AddRoot("/music").Id!.Value;
        database.Write(db =>
        {
            foreach (var track in new[]
            {
                Song(root, "Spring", "Rachel Podger", "The Four Seasons", 1, "Classical", "Antonio Vivaldi"),
                Song(root, "Summer", "Rachel Podger", "The Four Seasons", 2, "Classical", "Antonio Vivaldi"),
                Song(root, "Gloria", "Le Concert Spirituel", "Gloria", 1, "Baroque", "Vivaldi"),
                Song(root, "Come Together", "The Beatles", "Abbey Road", 1, "Rock", "Lennon-McCartney"),
            }) db.Insert(track);
            // As after a scan.
            LibraryQueries.RefreshComposerGroups(db);
        });

        Assert.Equal(["The Beatles"], database.Read(db => db.Artists(includingComposerAlbums: false)).Select(artist => artist.Name));
        var composers = database.Read(db => db.Composers());
        Assert.Equal(["Antonio Vivaldi"], composers.Select(composer => composer.Name));
        Assert.Equal(2, composers[0].AlbumCount);
        Assert.Equal(["Gloria", "The Four Seasons"], database.Read(db => db.AlbumsOfComposer("Antonio Vivaldi")).Select(album => album.Title).Order());
        Assert.True(database.Read(db => db.HasComposers()));
        // Performers still have their page.
        Assert.True(database.Read(db => db.HasArtist("rachel podger")));

        // Listed under its artist instead, from its page.
        var key = Track.MakeAlbumKey("The Four Seasons", null, "Rachel Podger", false);
        database.SetAlbumGrouping(ClassicalGrouping.Mode.Artist, key);
        Assert.Equal(["Rachel Podger", "The Beatles"], database.Read(db => db.Artists(includingComposerAlbums: false)).Select(artist => artist.Name));
        Assert.Equal(ClassicalGrouping.Mode.Artist, database.Read(db => db.AlbumGrouping(key)));
        database.SetAlbumGrouping(null, key);
        Assert.Equal(["The Beatles"], database.Read(db => db.Artists(includingComposerAlbums: false)).Select(artist => artist.Name));
        Assert.Null(database.Read(db => db.AlbumGrouping(key)));
        // Everyone else (links, pickers) still sees the performers.
        Assert.Equal(3, database.Read(db => db.Artists()).Count);

        // A fix that changes the genre moves the album back to Artists.
        var gloria = database.Read(db => db.AllTracks()).Where(track => track.Album == "Gloria").ToList();
        database.ApplyMetadata(gloria.ToDictionary(track => track.Id!.Value, _ => new TrackMetadata { Genre = "Pop" }), asOverrides: true);
        Assert.Equal(1, database.Read(db => db.Composers()).Single().AlbumCount);
    }

    /// <summary>A library made before Composers gets them when it is first opened (the migration works them out).</summary>
    [Fact]
    public void TheMigrationListsExistingAlbums()
    {
        using var scratch = new ScratchFolder();
        var path = scratch.Combine("Library.sqlite");
        using (var database = LibraryDatabase.Open(path))
        {
            var root = database.AddRoot("/music").Id!.Value;
            database.Write(db =>
            {
                db.Insert(Song(root, "Spring", "Rachel Podger", "The Four Seasons", 1, "Classical", "Vivaldi, Antonio"));
                // As before version 15: no composers worked out, no migration recorded.
                db.Execute("UPDATE track SET composerGroup = NULL");
                db.Execute("DELETE FROM grdb_migrations WHERE identifier = 'v15-composers'");
                db.Execute("DROP INDEX track_on_composerGroup");
                db.Execute("DROP TABLE albumGrouping");
                db.Execute("ALTER TABLE track DROP COLUMN composerGroup");
            });
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        using var reopened = LibraryDatabase.Open(path);
        Assert.Equal(["Antonio Vivaldi"], reopened.Read(db => db.Composers()).Select(composer => composer.Name));
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    /// <summary>The phone apps list by composer as the computer decided: the snapshot and the catalog carry each song's composer.</summary>
    [Fact]
    public void PhonesGetTheComposers()
    {
        using var database = LibraryDatabase.InMemory();
        var root = database.AddRoot("/music").Id!.Value;
        var vivaldi = Song(root, "Spring", "Rachel Podger", "The Four Seasons", 1, "Classical", "Vivaldi, Antonio");
        var beatles = TestLibrary.MakeTrack(root, "Something", "The Beatles", "Abbey Road", 2);
        database.Write(db =>
        {
            db.Insert(vivaldi);
            db.Insert(beatles);
            LibraryQueries.RefreshComposerGroups(db);
        });
        var paths = new Dictionary<long, string> { [vivaldi.Id!.Value] = "a.flac", [beatles.Id!.Value] = "b.flac" };
        var snapshot = database.Read(db => DeviceSnapshot.Build(db, paths));
        var catalog = database.Read(db => DeviceCatalog.Build(db, new DeviceSelection()));
        Assert.Equal("Antonio Vivaldi", snapshot.Songs.Single(song => song.Id == vivaldi.Id).Composer);
        Assert.Null(snapshot.Songs.Single(song => song.Id == beatles.Id).Composer);
        Assert.Equal("Antonio Vivaldi", catalog.Songs.Single(song => song.Id == vivaldi.Id).Composer);
    }
}
