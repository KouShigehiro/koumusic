using KouMusic.Services;
using Xunit;
using Xunit.Abstractions;

namespace KouMusic.Tests;

public sealed class ArtistFullCatalogTests
{
    private readonly ITestOutputHelper _output;

    public ArtistFullCatalogTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task ArtistAlbums_ReachOfficialAlbumCount()
    {
        if (Environment.GetEnvironmentVariable("KOU_LIVE_TEST") != "1") return;
        using var client = new NetEaseClient();
        var artists = await client.SearchArtistsAsync("ああああ");
        var artist = artists.First(item => item.Name == "ああああ");
        var all = await client.GetAllArtistAlbumsAsync(artist.Id, null);
        _output.WriteLine($"作者 {artist.Name}(id={artist.Id}) 官方专辑数标记 {artist.AlbumCount}，实际抓取 {all.Count} 张，去重 {all.Select(a => a.Id).Distinct().Count()} 张");
        Assert.Equal(59, all.Count);
        Assert.Equal(59, all.Select(album => album.Id).Distinct().Count());
        Assert.All(all, album => Assert.False(string.IsNullOrWhiteSpace(album.Name)));
    }

    [Fact]
    public async Task ArtistCatalog_CollectsAllSongsOfEveryAlbum()
    {
        if (Environment.GetEnvironmentVariable("KOU_LIVE_TEST") != "1") return;
        using var client = new NetEaseClient();
        var artists = await client.SearchArtistsAsync("ああああ");
        var artist = artists.First(item => item.Name == "ああああ");
        var catalog = await client.GetArtistCatalogAsync(artist.Id, null);
        var songs = catalog.AllSongs;
        var totalTracks = catalog.AlbumSongs.Values.Sum(list => list.Count);
        _output.WriteLine($"专辑 {catalog.Albums.Count} 张，曲目条目合计 {totalTracks} 首，去重后 {songs.Count} 首，服务端歌曲标记 {artist.MusicCount} 首，空专辑 {catalog.AlbumSongs.Count(pair => pair.Value.Count == 0)} 张");
        Assert.Equal(59, catalog.Albums.Count);
        Assert.Equal(catalog.Albums.Count, catalog.AlbumSongs.Count);
        Assert.True(totalTracks >= 270, $"曲目条目合计不足：{totalTracks}");
        Assert.True(songs.Count >= 270, $"去重曲目数量不足：{songs.Count}");
        Assert.Equal(songs.Count, songs.Select(song => song.Id).Distinct().Count());
        Assert.True(catalog.AlbumSongs.Count(pair => pair.Value.Count > 0) >= 55);
    }
}
