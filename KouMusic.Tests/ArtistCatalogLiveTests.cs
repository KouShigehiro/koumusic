using KouMusic.Models;
using KouMusic.Services;
using Xunit;
using Xunit.Abstractions;

namespace KouMusic.Tests;

public sealed class ArtistCatalogLiveTests
{
    private readonly ITestOutputHelper _output;

    public ArtistCatalogLiveTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task ArtistAlbums_AreFullyPaginatedAndSongsParsed()
    {
        if (Environment.GetEnvironmentVariable("KOU_LIVE_TEST") != "1") return;
        using var client = new NetEaseClient();
        var artists = await client.SearchArtistsAsync("张学友");
        Assert.NotEmpty(artists);
        var artist = artists.First(item => item.Name.Contains("张学友"));
        Assert.True(artist.AlbumCount > 20, $"专辑数异常：{artist.AlbumCount}");

        var firstPage = await client.GetArtistAlbumsAsync(artist.Id, 0, 50);
        Assert.NotEmpty(firstPage.Albums);
        var secondPage = await client.GetArtistAlbumsAsync(artist.Id, 50, 50);
        Assert.NotEmpty(secondPage.Albums);
        var all = await client.GetAllArtistAlbumsAsync(artist.Id, null);
        _output.WriteLine($"服务端标记 {artist.AlbumCount} 张；第1页 {firstPage.Albums.Count} 张(more={firstPage.More})；第2页 {secondPage.Albums.Count} 张(more={secondPage.More})；全量 {all.Count} 张");
        Assert.True(all.Count >= artist.AlbumCount - 10, $"全量专辑少于服务端标记：{all.Count} / {artist.AlbumCount}");
        Assert.True(all.Count >= firstPage.Albums.Count);
        Assert.Equal(all.Count, all.Select(album => album.Id).Distinct().Count());
        Assert.All(all, album => Assert.False(string.IsNullOrWhiteSpace(album.Name)));
        Assert.True(all.Count(album => album.PublishTime is not null) > all.Count / 2);

        var detailed = all.First(album => album.Size > 3);
        var detail = await client.GetAlbumDetailAsync(detailed.Id);
        Assert.NotEmpty(detail.Songs);
        Assert.All(detail.Songs, song => Assert.True(song.Id > 0));
        Assert.Equal(detail.Songs.Count, detail.Songs.Select(song => song.Id).Distinct().Count());
        Assert.All(detail.Songs, song => Assert.False(string.IsNullOrWhiteSpace(song.Album)));
        _output.WriteLine($"专辑《{detailed.Name}》解析到 {detail.Songs.Count} 首曲目，首曲：{detail.Songs[0].Name}");
    }

    [Fact]
    public async Task ArtistCatalog_CollectsEveryAlbumSong()
    {
        if (Environment.GetEnvironmentVariable("KOU_LIVE_TEST") != "1") return;
        using var client = new NetEaseClient();
        var artists = await client.SearchArtistsAsync("五月天");
        var artist = artists.First(item => item.Name == "五月天");
        var catalog = await client.GetArtistCatalogAsync(artist.Id, null);
        Assert.NotEmpty(catalog.Albums);
        Assert.Equal(catalog.Albums.Count, catalog.AlbumSongs.Count);
        var songs = catalog.AllSongs;
        _output.WriteLine($"专辑 {catalog.Albums.Count} 张，去重曲目 {songs.Count} 首");
        Assert.True(songs.Count >= catalog.Albums.Count);
        Assert.Equal(songs.Count, songs.Select(song => song.Id).Distinct().Count());
        Assert.All(catalog.Albums, album => Assert.NotEmpty(catalog.AlbumSongs[album.Id]));
    }

    [Fact]
    public async Task ArtistHotSongs_StillAvailable()
    {
        if (Environment.GetEnvironmentVariable("KOU_LIVE_TEST") != "1") return;
        using var client = new NetEaseClient();
        var artists = await client.SearchArtistsAsync("陈奕迅");
        var artist = artists.First(item => item.Name == "陈奕迅");
        var hot = await client.GetArtistHotSongsAsync(artist.Id);
        Assert.NotEmpty(hot);
        Assert.True(hot.Count <= 100);
        _output.WriteLine($"热门歌曲 {hot.Count} 首，首曲：{hot[0].Name}");
    }
}
