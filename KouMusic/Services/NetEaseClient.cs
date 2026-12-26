using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using KouMusic.Models;

namespace KouMusic.Services;

public sealed class NetEaseApiException(string message, int? code = null) : Exception(message)
{
    public int? Code { get; } = code;
    public bool IsRateLimited => Code == -460 || Message.Contains("频繁", StringComparison.Ordinal) ||
                                 Message.Contains("稍后", StringComparison.Ordinal) ||
                                 Message.Contains("限制", StringComparison.Ordinal);
}

public sealed class NetEaseClient : IDisposable
{
    private const string ApiHost = "https://music.163.com";
    private const string InterfaceHost = "https://interface.music.163.com";
    private readonly HttpClientHandler _handler;
    private readonly CookieContainer _cookies = new();

    public HttpClient Http { get; }

    public NetEaseClient()
    {
        _handler = new HttpClientHandler
        {
            CookieContainer = _cookies,
            UseCookies = true,
            AutomaticDecompression = DecompressionMethods.All
        };
        Http = new HttpClient(_handler) { Timeout = TimeSpan.FromSeconds(30) };
        Http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        Http.DefaultRequestHeaders.Referrer = new Uri("https://music.163.com/");
        Http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9");
        SetCookie("os", "pc");
        SetCookie("appver", "3.0.18.203152");
    }

    public bool RestoreSession()
    {
        var entries = SettingsStore.LoadCookies();
        if (entries.Count == 0) return false;
        foreach (var entry in entries)
        {
            try
            {
                var cookie = new Cookie(entry.Name, entry.Value, entry.Path, entry.Domain.TrimStart('.'))
                {
                    Secure = entry.Secure
                };
                _cookies.Add(new Uri(ApiHost), cookie);
            }
            catch { }
        }
        return true;
    }

    public void SaveSession()
    {
        var entries = _cookies.GetAllCookies().Cast<Cookie>().Select(c => new CookieEntry
        {
            Name = c.Name,
            Value = c.Value,
            Domain = c.Domain,
            Path = c.Path,
            Secure = c.Secure
        });
        SettingsStore.SaveCookies(entries);
    }

    public void Logout()
    {
        foreach (Cookie cookie in _cookies.GetAllCookies()) cookie.Expired = true;
        SettingsStore.ClearCookies();
    }

    public async Task<QrLoginSession> CreateQrLoginAsync(CancellationToken token = default)
    {
        var root = await PostApiAsync("/api/login/qrcode/unikey", new Dictionary<string, string>
        {
            ["type"] = "1"
        }, token);
        EnsureCode(root);
        var key = root.GetProperty("unikey").GetString() ?? throw new NetEaseApiException("未获取到登录二维码。");
        return new QrLoginSession(key, $"https://music.163.com/login?codekey={Uri.EscapeDataString(key)}");
    }

    public async Task<QrLoginResult> PollQrLoginAsync(string key, CancellationToken token = default)
    {
        var root = await PostApiAsync("/api/login/qrcode/client/login", new Dictionary<string, string>
        {
            ["key"] = key,
            ["type"] = "1"
        }, token);
        var code = ReadInt(root, "code");
        var message = ReadString(root, "message");
        var result = code switch
        {
            800 => QrLoginStatus.Expired,
            801 => QrLoginStatus.Waiting,
            802 => QrLoginStatus.Scanned,
            803 => QrLoginStatus.Success,
            _ => QrLoginStatus.Waiting
        };
        if (result == QrLoginStatus.Success) SaveSession();
        return new QrLoginResult(result, message, code);
    }

    public async Task<AccountProfile> GetAccountAsync(CancellationToken token = default)
    {
        var root = await PostApiAsync("/api/nuser/account/get", new Dictionary<string, string>(), token);
        EnsureCode(root);
        if (!root.TryGetProperty("profile", out var profile) || profile.ValueKind != JsonValueKind.Object)
            throw new NetEaseApiException("登录状态已失效，请重新扫码登录。");
        var account = root.TryGetProperty("account", out var value) ? value : default;
        return new AccountProfile
        {
            UserId = ReadLong(profile, "userId"),
            Nickname = ReadString(profile, "nickname"),
            AvatarUrl = ReadString(profile, "avatarUrl"),
            VipType = account.ValueKind == JsonValueKind.Object ? ReadInt(account, "vipType") : 0
        };
    }

    public async Task<IReadOnlyList<PlaylistItem>> GetUserPlaylistsAsync(long userId, CancellationToken token = default)
    {
        JsonElement root;
        try
        {
            root = await PostApiAsync("/api/user/playlist", new Dictionary<string, string>
            {
                ["uid"] = userId.ToString(CultureInfo.InvariantCulture),
                ["limit"] = "1000",
                ["offset"] = "0"
            }, token);
        }
        catch (NetEaseApiException)
        {
            root = await PostWeapiAsync("/weapi/user/playlist", new
            {
                uid = userId.ToString(CultureInfo.InvariantCulture),
                limit = 1000,
                offset = 0,
                includeVideo = true
            }, token);
        }
        EnsureCode(root);
        if (!root.TryGetProperty("playlist", out var playlists)) return [];
        return playlists.EnumerateArray().Select(item => new PlaylistItem
        {
            Id = ReadLong(item, "id"),
            Name = ReadString(item, "name"),
            CoverUrl = ReadString(item, "coverImgUrl"),
            TrackCount = ReadInt(item, "trackCount"),
            Creator = item.TryGetProperty("creator", out var creator) ? ReadString(creator, "nickname") : ""
        }).ToList();
    }

    public async Task<IReadOnlyList<SongItem>> GetPlaylistSongsAsync(long playlistId, CancellationToken token = default)
    {
        var root = await PostApiAsync("/api/v6/playlist/detail", new Dictionary<string, string>
        {
            ["id"] = playlistId.ToString(CultureInfo.InvariantCulture),
            ["n"] = "100000",
            ["s"] = "8"
        }, token);
        EnsureCode(root);
        if (!root.TryGetProperty("playlist", out var playlist)) return [];
        if (playlist.TryGetProperty("tracks", out var tracks) && tracks.ValueKind == JsonValueKind.Array && tracks.GetArrayLength() > 0)
        {
            var songs = tracks.EnumerateArray().Select(song => ParseSong(song)).Where(s => s.Id > 0).ToList();
            var expected = playlist.TryGetProperty("trackIds", out var ids) ? ids.GetArrayLength() : songs.Count;
            if (songs.Count >= expected) return songs;
        }
        if (!playlist.TryGetProperty("trackIds", out var trackIds)) return [];
        var songIds = trackIds.EnumerateArray().Select(t => ReadLong(t, "id")).Where(id => id > 0);
        return await GetSongsByIdsAsync(songIds, token);
    }

    public async Task<IReadOnlyList<SongItem>> GetSongsByIdsAsync(IEnumerable<long> ids, CancellationToken token = default)
    {
        var result = new List<SongItem>();
        foreach (var batch in ids.Distinct().Chunk(500))
        {
            var payload = "[" + string.Join(",", batch.Select(id => $"{{\"id\":{id}}}")) + "]";
            var root = await PostApiAsync("/api/v3/song/detail", new Dictionary<string, string>
            {
                ["c"] = payload
            }, token);
            EnsureCode(root);
            if (root.TryGetProperty("songs", out var songs))
                result.AddRange(songs.EnumerateArray().Select(song => ParseSong(song)).Where(s => s.Id > 0));
        }
        return result;
    }

    public async Task<IReadOnlyList<SongItem>> SearchSongsAsync(string keyword, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return [];
        JsonElement root;
        try
        {
            root = await PostApiAsync("/api/cloudsearch/pc", new Dictionary<string, string>
            {
                ["s"] = keyword,
                ["type"] = "1",
                ["limit"] = "50",
                ["offset"] = "0",
                ["total"] = "true"
            }, token);
        }
        catch (NetEaseApiException)
        {
            root = await PostWeapiAsync("/weapi/cloudsearch/get/web", new
            {
                s = keyword,
                type = 1,
                limit = 50,
                offset = 0,
                total = true
            }, token);
        }
        EnsureCode(root);
        if (!root.TryGetProperty("result", out var result) || !result.TryGetProperty("songs", out var songs))
            return [];
        return songs.EnumerateArray().Select(song => ParseSong(song)).Where(s => s.Id > 0).ToList();
    }

    internal bool DisableEapiForTests { get; set; }

    private static readonly Dictionary<string, string[]> QualityFallbacks = new(StringComparer.OrdinalIgnoreCase)
    {
        ["jymaster"] = ["hires", "lossless", "exhigh", "higher", "standard"],
        ["hires"] = ["lossless", "exhigh", "higher", "standard"],
        ["lossless"] = ["exhigh", "higher", "standard"],
        ["jyeffect"] = ["lossless", "exhigh", "higher", "standard"],
        ["sky"] = ["lossless", "exhigh", "higher", "standard"],
        ["dolby"] = ["lossless", "exhigh", "higher", "standard"],
        ["exhigh"] = ["higher", "standard"],
        ["higher"] = ["standard"],
        ["standard"] = []
    };

    internal static IReadOnlyList<string> BuildQualityFallbackChain(string level)
    {
        var normalized = string.IsNullOrWhiteSpace(level) ? "standard" : level;
        var chain = new List<string> { normalized };
        if (QualityFallbacks.TryGetValue(normalized, out var fallbacks)) chain.AddRange(fallbacks);
        else chain.AddRange(["lossless", "exhigh", "higher", "standard"]);
        return chain.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static int LevelBitrate(string level) => level.ToLowerInvariant() switch
    {
        "standard" => 128000,
        "higher" => 192000,
        "exhigh" => 320000,
        _ => 999000
    };

    public async Task<SongUrlInfo> GetSongUrlAsync(long songId, string level, CancellationToken token = default)
    {
        var chain = BuildQualityFallbackChain(level);
        NetEaseApiException? lastError = null;
        foreach (var candidate in chain)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var lookup = await RequestSongUrlAsync(songId, candidate, token);
                if (lookup.Info is not null) return lookup.Info;
                lastError = new NetEaseApiException(lookup.Message, lookup.Code);
            }
            catch (NetEaseApiException error) when (IsAccountOrRateLimitError(error))
            {
                throw;
            }
            catch (NetEaseApiException error)
            {
                lastError = error;
            }
            catch (HttpRequestException)
            {
                lastError = new NetEaseApiException("网络连接失败，请检查网络或稍后重试。");
            }
            catch (TaskCanceledException) when (!token.IsCancellationRequested)
            {
                lastError = new NetEaseApiException("请求超时，请稍后重试。");
            }
        }
        throw lastError ?? new NetEaseApiException("未返回下载地址，请检查账户权限或稍后重试。");
    }

    private sealed record SongUrlLookup(SongUrlInfo? Info, string Message, int Code);

    private static bool IsRecoverableApiError(Exception error, CancellationToken token)
    {
        if (error is OperationCanceledException && token.IsCancellationRequested) return false;
        return error is NetEaseApiException or HttpRequestException or TaskCanceledException;
    }

    private static bool IsAccountOrRateLimitError(NetEaseApiException error) =>
        error.Code is 301 or 401 or -110 or -460 or -447;

    private async Task<SongUrlLookup> RequestSongUrlAsync(long songId, string level, CancellationToken token)
    {
        var ids = $"[{songId}]";
        var encodeType = level is "standard" or "higher" or "exhigh" ? "mp3" : "flac";
        var payload = new Dictionary<string, object>
        {
            ["ids"] = ids,
            ["level"] = level,
            ["encodeType"] = encodeType,
            ["header"] = "{}"
        };
        var form = new Dictionary<string, string>
        {
            ["ids"] = ids,
            ["level"] = level,
            ["encodeType"] = encodeType
        };

        JsonElement? root = null;
        Exception? lastEndpointError = null;

        if (!DisableEapiForTests)
        {
            try
            {
                root = await WithRetryAsync(async () =>
                {
                    var result = await PostEapiAsync("/api/song/enhance/player/url/v1", payload, token);
                    EnsureCode(result);
                    return result;
                }, token, attempts: 3, initialDelayMs: 400);
            }
            catch (Exception error) when (IsRecoverableApiError(error, token))
            {
                if (error is NetEaseApiException apiError && IsAccountOrRateLimitError(apiError)) throw;
                lastEndpointError = error;
            }
        }

        if (root is null)
        {
            try
            {
                root = await WithRetryAsync(async () =>
                {
                    var result = await PostApiAsync("/api/song/enhance/player/url/v1", form, token);
                    EnsureCode(result);
                    return result;
                }, token, attempts: 3, initialDelayMs: 400);
            }
            catch (Exception error) when (IsRecoverableApiError(error, token))
            {
                if (error is NetEaseApiException apiError && IsAccountOrRateLimitError(apiError)) throw;
                lastEndpointError = error;
            }
        }

        if (root is null)
        {
            var legacyForm = new Dictionary<string, string>
            {
                ["ids"] = ids,
                ["br"] = LevelBitrate(level).ToString(CultureInfo.InvariantCulture)
            };
            try
            {
                root = await WithRetryAsync(async () =>
                {
                    var result = await PostApiAsync("/api/song/enhance/player/url", legacyForm, token);
                    EnsureCode(result);
                    return result;
                }, token, attempts: 3, initialDelayMs: 400);
            }
            catch (Exception error) when (IsRecoverableApiError(error, token))
            {
                if (error is NetEaseApiException apiError && IsAccountOrRateLimitError(apiError)) throw;
                lastEndpointError = error;
            }
        }

        if (root is null)
        {
            if (lastEndpointError is NetEaseApiException apiError) throw apiError;
            if (lastEndpointError is OperationCanceledException) throw new NetEaseApiException("请求超时，请稍后重试。");
            throw new NetEaseApiException("音乐服务暂时不可用，请稍后重试。");
        }

        var value = root.Value;
        if (!value.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0)
            return new SongUrlLookup(null, "未返回下载地址，请检查账户权限或稍后重试。", 0);
        var item = data[0];
        var url = ReadString(item, "url");
        if (string.IsNullOrWhiteSpace(url))
        {
            var code = ReadInt(item, "code");
            var message = code == 404
                ? "当前账户无此音质的播放或下载权限。"
                : $"歌曲暂不可下载（接口代码 {code}）。";
            return new SongUrlLookup(null, message, code);
        }
        if (item.TryGetProperty("freeTrialInfo", out var trial) && trial.ValueKind == JsonValueKind.Object)
            return new SongUrlLookup(null, "当前账户仅可试听该歌曲，无法下载完整音轨。", 0);
        return new SongUrlLookup(new SongUrlInfo
        {
            Id = ReadLong(item, "id"),
            Url = url,
            Level = ReadString(item, "level"),
            Type = ReadString(item, "type"),
            Size = ReadLong(item, "size"),
            Bitrate = ReadInt(item, "br"),
            Md5 = ReadString(item, "md5")
        }, "", 200);
    }

    public async Task<byte[]?> GetCoverAsync(string? url, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        try
        {
            using var response = await Http.GetAsync(url, token);
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync(token);
            return bytes.Length <= 10 * 1024 * 1024 ? bytes : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<ArtistItem>> SearchArtistsAsync(string keyword, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return [];
        JsonElement root;
        try
        {
            root = await PostApiAsync("/api/cloudsearch/pc", new Dictionary<string, string>
            {
                ["s"] = keyword,
                ["type"] = "100",
                ["limit"] = "30",
                ["offset"] = "0",
                ["total"] = "true"
            }, token);
        }
        catch (NetEaseApiException)
        {
            root = await PostWeapiAsync("/weapi/cloudsearch/get/web", new
            {
                s = keyword,
                type = 100,
                limit = 30,
                offset = 0,
                total = true
            }, token);
        }
        EnsureCode(root);
        if (!root.TryGetProperty("result", out var result) || !result.TryGetProperty("artists", out var artists))
            return [];
        return artists.EnumerateArray().Select(ParseArtist).Where(artist => artist.Id > 0 && artist.Name.Length > 0).ToList();
    }

    public async Task<ArtistAlbumPage> GetArtistAlbumsAsync(long artistId, int offset, int limit = 50, CancellationToken token = default)
    {
        if (artistId <= 0) throw new ArgumentOutOfRangeException(nameof(artistId));
        limit = Math.Clamp(limit, 1, 100);
        offset = Math.Max(0, offset);
        JsonElement root;
        try
        {
            root = await WithRetryAsync(() => PostWeapiAsync($"/weapi/artist/albums/{artistId}", new
            {
                limit,
                offset,
                total = true
            }, token), token);
        }
        catch (NetEaseApiException)
        {
            root = await WithRetryAsync(() => PostApiAsync($"/api/artist/albums/{artistId}", new Dictionary<string, string>
            {
                ["limit"] = limit.ToString(CultureInfo.InvariantCulture),
                ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
                ["total"] = "true"
            }, token), token);
        }
        EnsureCode(root);
        var albums = new List<AlbumItem>();
        if (root.TryGetProperty("hotAlbums", out var hotAlbums) && hotAlbums.ValueKind == JsonValueKind.Array)
            albums.AddRange(hotAlbums.EnumerateArray().Select(ParseAlbum).Where(album => album.Id > 0));
        else if (root.TryGetProperty("albums", out var list) && list.ValueKind == JsonValueKind.Array)
            albums.AddRange(list.EnumerateArray().Select(ParseAlbum).Where(album => album.Id > 0));

        var more = root.TryGetProperty("more", out var moreValue) && moreValue.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? moreValue.GetBoolean()
            : albums.Count >= limit;
        return new ArtistAlbumPage(albums, more && albums.Count > 0);
    }

    public async Task<IReadOnlyList<AlbumItem>> GetAllArtistAlbumsAsync(
        long artistId,
        IProgress<string>? status = null,
        CancellationToken token = default)
    {
        const int pageSize = 50;
        const int maximumAlbums = 3000;
        var result = new List<AlbumItem>();
        var seen = new HashSet<long>();
        var offset = 0;
        while (offset < maximumAlbums)
        {
            var page = await GetArtistAlbumsAsync(artistId, offset, pageSize, token);
            foreach (var album in page.Albums)
                if (seen.Add(album.Id)) result.Add(album);
            status?.Report($"已获取 {result.Count} 张专辑");
            if (!page.More || page.Albums.Count == 0) break;
            offset += pageSize;
            await Task.Delay(120, token);
        }
        return result.OrderByDescending(album => album.PublishTime ?? DateTime.MinValue).ToList();
    }

    public async Task<IReadOnlyList<SongItem>> GetArtistHotSongsAsync(long artistId, CancellationToken token = default)
    {
        JsonElement root;
        try
        {
            root = await WithRetryAsync(() => PostWeapiAsync($"/weapi/v1/artist/{artistId}", new { csrf_token = "" }, token), token);
        }
        catch (NetEaseApiException)
        {
            root = await WithRetryAsync(() => PostApiAsync($"/api/v1/artist/{artistId}", new Dictionary<string, string>(), token), token);
        }
        EnsureCode(root);
        if (root.TryGetProperty("hotSongs", out var hotSongs) && hotSongs.ValueKind == JsonValueKind.Array)
            return hotSongs.EnumerateArray().Select(song => ParseSong(song)).Where(song => song.Id > 0).ToList();
        return [];
    }

    public async Task<AlbumDetail> GetAlbumDetailAsync(long albumId, CancellationToken token = default)
    {
        if (albumId <= 0) throw new ArgumentOutOfRangeException(nameof(albumId));
        JsonElement root;
        try
        {
            root = await WithRetryAsync(() => PostApiAsync($"/api/v1/album/{albumId}", new Dictionary<string, string>(), token), token);
        }
        catch (NetEaseApiException)
        {
            root = await WithRetryAsync(() => PostWeapiAsync($"/weapi/v1/album/{albumId}", new { csrf_token = "" }, token), token);
        }
        EnsureCode(root);
        var detail = new AlbumDetail();
        if (root.TryGetProperty("album", out var album) && album.ValueKind == JsonValueKind.Object)
        {
            detail.Album = ParseAlbum(album);
            detail.Description = ReadString(album, "description");
        }
        detail.Album.Id = detail.Album.Id > 0 ? detail.Album.Id : albumId;
        if (root.TryGetProperty("songs", out var songs) && songs.ValueKind == JsonValueKind.Array)
        {
            var parsed = songs.EnumerateArray().Select(song => ParseSong(song, detail.Album.Name, detail.Album.ArtistName))
                .Where(song => song.Id > 0).ToList();
            if (parsed.Count > 0 && !string.IsNullOrWhiteSpace(detail.Album.CoverUrl))
                foreach (var song in parsed.Where(song => string.IsNullOrWhiteSpace(song.CoverUrl)))
                    song.CoverUrl = detail.Album.CoverUrl;
            detail.Songs = parsed;
            if (detail.Album.Size <= 0) detail.Album.Size = parsed.Count;
        }
        return detail;
    }

    public async Task<ArtistCatalog> GetArtistCatalogAsync(
        long artistId,
        IProgress<string>? status = null,
        CancellationToken token = default)
    {
        var catalog = new ArtistCatalog
        {
            Artist = await GetArtistDetailAsync(artistId, token)
        };
        catalog.Albums = await GetAllArtistAlbumsAsync(artistId, status, token);
        var albumSongs = new Dictionary<long, IReadOnlyList<SongItem>>();
        for (var index = 0; index < catalog.Albums.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var album = catalog.Albums[index];
            status?.Report($"正在读取专辑曲目 {index + 1}/{catalog.Albums.Count}：{album.Name}");
            try
            {
                var detail = await GetAlbumDetailAsync(album.Id, token);
                album.Size = detail.Songs.Count > 0 ? detail.Songs.Count : album.Size;
                albumSongs[album.Id] = detail.Songs;
            }
            catch (NetEaseApiException)
            {
                albumSongs[album.Id] = [];
            }
            await Task.Delay(200, token);
        }
        catalog.AlbumSongs = albumSongs;
        return catalog;
    }

    private static async Task<JsonElement> WithRetryAsync(Func<Task<JsonElement>> action, CancellationToken token, int attempts = 4, int initialDelayMs = 700)
    {
        var delay = initialDelayMs;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await action();
            }
            catch (NetEaseApiException error) when (attempt < attempts && error.IsRateLimited)
            {
                await Task.Delay(delay, token);
                delay *= 2;
            }
        }
    }

    private async Task<ArtistItem> GetArtistDetailAsync(long artistId, CancellationToken token)
    {
        try
        {
            var page = await GetArtistAlbumsAsync(artistId, 0, 1, token);
            return new ArtistItem { Id = artistId, Name = page.Albums.FirstOrDefault()?.ArtistName ?? "" };
        }
        catch (NetEaseApiException)
        {
            return new ArtistItem { Id = artistId };
        }
    }

    private static ArtistItem ParseArtist(JsonElement artist)
    {
        var aliases = artist.TryGetProperty("alias", out var alias) && alias.ValueKind == JsonValueKind.Array
            ? string.Join(" / ", alias.EnumerateArray().Select(item => item.GetString()).Where(text => !string.IsNullOrWhiteSpace(text)))
            : "";
        var avatar = ReadString(artist, "picUrl");
        if (string.IsNullOrWhiteSpace(avatar)) avatar = ReadString(artist, "img1v1Url");
        return new ArtistItem
        {
            Id = ReadLong(artist, "id"),
            Name = ReadString(artist, "name"),
            AvatarUrl = avatar,
            AliasText = aliases,
            AlbumCount = ReadInt(artist, "albumSize"),
            MusicCount = ReadInt(artist, "musicSize")
        };
    }

    private static AlbumItem ParseAlbum(JsonElement album)
    {
        var artists = album.TryGetProperty("artists", out var artistList) && artistList.ValueKind == JsonValueKind.Array
            ? string.Join(" / ", artistList.EnumerateArray().Select(item => ReadString(item, "name"))
                .Where(name => !string.IsNullOrWhiteSpace(name)))
            : "";
        var publish = ReadLong(album, "publishTime");
        DateTime? publishTime = null;
        if (publish > 0)
        {
            try { publishTime = DateTimeOffset.FromUnixTimeMilliseconds(publish).LocalDateTime.Date; }
            catch (ArgumentOutOfRangeException) { }
        }
        return new AlbumItem
        {
            Id = ReadLong(album, "id"),
            Name = ReadString(album, "name"),
            CoverUrl = ReadString(album, "picUrl"),
            ArtistName = artists,
            Company = ReadString(album, "company"),
            PublishTime = publishTime,
            Size = ReadInt(album, "size")
        };
    }

    public async Task<LyricResult> GetLyricsAsync(long songId, CancellationToken token = default)
    {
        var root = await PostApiAsync("/api/song/lyric", new Dictionary<string, string>
        {
            ["id"] = songId.ToString(CultureInfo.InvariantCulture),
            ["lv"] = "1",
            ["kv"] = "1",
            ["tv"] = "-1",
            ["rv"] = "-1",
            ["yv"] = "1"
        }, token);
        EnsureCode(root);
        var original = root.TryGetProperty("lrc", out var lyric) ? ReadString(lyric, "lyric") : "";
        var translated = root.TryGetProperty("tlyric", out var translation) ? ReadString(translation, "lyric") : "";
        return new LyricResult(original, translated);
    }

    private async Task<JsonElement> PostApiAsync(string path, Dictionary<string, string> form, CancellationToken token) =>
        await SendFormAsync(ApiHost + path, form, token);

    private async Task<JsonElement> PostWeapiAsync(string path, object payload, CancellationToken token) =>
        await SendFormAsync(ApiHost + path, NetEaseCrypto.Weapi(payload), token);

    private async Task<JsonElement> PostEapiAsync(string path, object payload, CancellationToken token)
    {
        var requestPath = path.StartsWith("/api/", StringComparison.Ordinal) ? "/eapi/" + path[5..] : path;
        return await SendFormAsync(InterfaceHost + requestPath, NetEaseCrypto.Eapi(path, payload), token);
    }

    private async Task<JsonElement> SendFormAsync(string url, IEnumerable<KeyValuePair<string, string>> form, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new FormUrlEncodedContent(form);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await Http.SendAsync(request, token);
        var json = await response.Content.ReadAsStringAsync(token);
        if (!response.IsSuccessStatusCode)
            throw new NetEaseApiException($"音乐服务返回 HTTP {(int)response.StatusCode}。");
        if (string.IsNullOrWhiteSpace(json)) throw new NetEaseApiException("音乐服务返回了空响应。");
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new NetEaseApiException("音乐服务响应格式异常，请检查网络连接。");
        }
    }

    private static void EnsureCode(JsonElement root)
    {
        var code = ReadInt(root, "code");
        if (code == 200) return;
        var message = ReadString(root, "message");
        if (string.IsNullOrWhiteSpace(message)) message = ReadString(root, "msg");
        throw new NetEaseApiException(code switch
        {
            301 => "登录状态已失效，请重新扫码登录。",
            401 => "当前账户没有访问权限。",
            -460 => "网络环境被音乐服务限制，请稍后重试。",
            _ => string.IsNullOrWhiteSpace(message) ? $"音乐服务请求失败（代码 {code}）。" : message
        }, code);
    }

    private static SongItem ParseSong(JsonElement song, string? fallbackAlbum = null, string? fallbackArtist = null)
    {
        var artists = new List<string>();
        var artistProperty = song.TryGetProperty("ar", out var ar) ? ar : song.TryGetProperty("artists", out var arts) ? arts : default;
        if (artistProperty.ValueKind == JsonValueKind.Array)
            artists.AddRange(artistProperty.EnumerateArray().Select(a => ReadString(a, "name")).Where(n => n.Length > 0));
        var album = song.TryGetProperty("al", out var al) ? al : song.TryGetProperty("album", out var a) ? a : default;
        var albumName = album.ValueKind == JsonValueKind.Object ? ReadString(album, "name") : "";
        if (string.IsNullOrWhiteSpace(albumName)) albumName = fallbackAlbum ?? "";
        var artistText = artists.Count > 0 ? string.Join(" / ", artists) : fallbackArtist ?? "";
        return new SongItem
        {
            Id = ReadLong(song, "id"),
            AlbumId = album.ValueKind == JsonValueKind.Object ? ReadLong(album, "id") : 0,
            Name = ReadString(song, "name"),
            Artists = string.IsNullOrWhiteSpace(artistText) ? "未知艺人" : artistText,
            Album = string.IsNullOrWhiteSpace(albumName) ? "未知专辑" : albumName,
            DurationMs = ReadLong(song, "dt") is > 0 and var duration ? duration : ReadLong(song, "duration"),
            Year = ReadYear(song, album),
            Track = (uint)Math.Clamp(ReadLong(song, "no"), 0, uint.MaxValue),
            Disc = (uint)Math.Clamp(ReadLong(song, "cd"), 0, uint.MaxValue),
            CoverUrl = album.ValueKind == JsonValueKind.Object ? ReadString(album, "picUrl") : ""
        };
    }

    private static uint ReadYear(JsonElement song, JsonElement album)
    {
        var timestamp = ReadLong(song, "publishTime");
        if (timestamp <= 0 && album.ValueKind == JsonValueKind.Object) timestamp = ReadLong(album, "publishTime");
        if (timestamp <= 0) return 0;
        try { return (uint)DateTimeOffset.FromUnixTimeMilliseconds(timestamp).Year; }
        catch (ArgumentOutOfRangeException) { return 0; }
    }

    private static string ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static long ReadLong(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out number)) return number;
        return 0;
    }

    private static int ReadInt(JsonElement element, string name) => (int)Math.Clamp(ReadLong(element, name), int.MinValue, int.MaxValue);

    private void SetCookie(string name, string value) => _cookies.Add(new Uri(ApiHost), new Cookie(name, value));

    public void Dispose()
    {
        Http.Dispose();
        _handler.Dispose();
    }
}
