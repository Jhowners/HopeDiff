using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ApexCoach.Services;

public sealed class DdragonChampionInfo
{
    public string Id { get; set; } = "";
    public string Key { get; set; } = "0";
    public string Name { get; set; } = "";
    public string ImageFull { get; set; } = "";
}

public sealed class DdragonItemInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int TotalGold { get; set; }
    public HashSet<string> Tags { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string ImageFull { get; set; } = "";
}

public sealed class DataDragonService
{
    private readonly HttpClient _http;
    private readonly string _cacheDir;
    private readonly string _iconsDir;
    private readonly ConcurrentDictionary<string, ImageSource> _imageMemCache = new();
    private readonly ConcurrentDictionary<string, byte> _failedUrls = new();
    private readonly SemaphoreSlim _downloadSlots = new(8);

    public string Version { get; private set; } = "16.23.1";
    public string Locale { get; private set; } = "en_US";
    public bool Loaded { get; private set; }

    public Dictionary<string, DdragonChampionInfo> ChampionsById { get; } = new(StringComparer.Ordinal);
    public Dictionary<int, DdragonChampionInfo> ChampionsByKey { get; } = new();
    public Dictionary<string, DdragonChampionInfo> ChampionsByNameLower { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, DdragonItemInfo> ItemsById { get; } = new(StringComparer.Ordinal);
    public Dictionary<int, (string Name, string IconRel)> RunesById { get; } = new();
    public Dictionary<int, string> SummonersByKey { get; } = new();

    public DataDragonService(string dataCacheDir)
    {
        _cacheDir = dataCacheDir;
        _iconsDir = Path.Combine(_cacheDir, "icons");
        Directory.CreateDirectory(_cacheDir);
        Directory.CreateDirectory(_iconsDir);
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(4.5) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("HopeDiff/2.0");
    }

    public bool TryLoadDiskCache(string locale = "en_US")
    {
        Locale = string.IsNullOrWhiteSpace(locale) ? "en_US" : locale;
        string suffix = Locale == "en_US" ? "" : $"_{Locale}";

        string? ver = null;
        var verCache = Path.Combine(_cacheDir, "versions.json");
        if (File.Exists(verCache))
        {
            try
            {
                var arr = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(verCache));
                if (arr is { Count: > 0 }) ver = arr[0];
            }
            catch { }
        }
        if (string.IsNullOrEmpty(ver))
        {
            var latestChamp = Directory.GetFiles(_cacheDir, $"champion_*{suffix}.json")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (latestChamp != null)
            {
                var fn = Path.GetFileNameWithoutExtension(latestChamp);
                var rawVer = fn["champion_".Length..];
                if (!string.IsNullOrEmpty(suffix) && rawVer.EndsWith(suffix, StringComparison.Ordinal))
                    rawVer = rawVer[..^suffix.Length];
                ver = rawVer;
            }
        }
        if (string.IsNullOrEmpty(ver)) return false;

        string cPath = Path.Combine(_cacheDir, $"champion_{ver}{suffix}.json");
        string iPath = Path.Combine(_cacheDir, $"item_{ver}{suffix}.json");
        string rPath = Path.Combine(_cacheDir, $"runes_{ver}{suffix}.json");
        string sPath = Path.Combine(_cacheDir, $"summoner_{ver}{suffix}.json");

        if (!File.Exists(cPath) || !File.Exists(iPath) || !File.Exists(rPath) || !File.Exists(sPath))
            return false;

        try
        {
            string cJson = File.ReadAllText(cPath);
            string iJson = File.ReadAllText(iPath);
            string rJson = File.ReadAllText(rPath);
            string sJson = File.ReadAllText(sPath);
            if (cJson.Length < 100 || iJson.Length < 100 || rJson.Length < 100 || sJson.Length < 100)
                return false;

            Version = ver;
            IndexChampions(cJson);
            IndexItems(iJson);
            IndexRunes(rJson);
            IndexSummoners(sJson);
            Loaded = true;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> CheckForNewerPatchAsync(string locale = "en_US")
    {
        var verCache = Path.Combine(_cacheDir, "versions.json");
        if (File.Exists(verCache) && (DateTime.UtcNow - File.GetLastWriteTimeUtc(verCache)).TotalHours <= 6)
            return false;

        try
        {
            var raw = await _http.GetStringAsync("https://ddragon.leagueoflegends.com/api/versions.json");
            await File.WriteAllTextAsync(verCache, raw);
            var arr = JsonSerializer.Deserialize<List<string>>(raw);
            if (arr is { Count: > 0 } && !string.Equals(arr[0], Version, StringComparison.Ordinal))
            {
                await LoadAsync(false, locale);
                return true;
            }
        }
        catch { }
        return false;
    }

    public async Task<string> LoadAsync(bool forceRefresh = false, string locale = "en_US")
    {
        Locale = string.IsNullOrWhiteSpace(locale) ? "en_US" : locale;
        string ver = await FetchLatestVersionAsync(forceRefresh);
        Version = ver;
        string suffix = Locale == "en_US" ? "" : $"_{Locale}";

        var champTask = LoadJsonCachedAsync($"champion_{ver}{suffix}.json",
            $"https://ddragon.leagueoflegends.com/cdn/{ver}/data/{Locale}/champion.json", forceRefresh);
        var itemTask = LoadJsonCachedAsync($"item_{ver}{suffix}.json",
            $"https://ddragon.leagueoflegends.com/cdn/{ver}/data/{Locale}/item.json", forceRefresh);
        var runeTask = LoadJsonCachedAsync($"runes_{ver}{suffix}.json",
            $"https://ddragon.leagueoflegends.com/cdn/{ver}/data/{Locale}/runesReforged.json", forceRefresh);
        var summTask = LoadJsonCachedAsync($"summoner_{ver}{suffix}.json",
            $"https://ddragon.leagueoflegends.com/cdn/{ver}/data/{Locale}/summoner.json", forceRefresh);

        await Task.WhenAll(champTask, itemTask, runeTask, summTask);

        IndexChampions(await champTask);
        IndexItems(await itemTask);
        IndexRunes(await runeTask);
        IndexSummoners(await summTask);
        Loaded = true;
        return ver;
    }

    private async Task<string> FetchLatestVersionAsync(bool forceRefresh)
    {
        var verCache = Path.Combine(_cacheDir, "versions.json");
        try
        {
            if (forceRefresh || !File.Exists(verCache) || (DateTime.UtcNow - File.GetLastWriteTimeUtc(verCache)).TotalHours > 6)
            {
                var raw = await _http.GetStringAsync("https://ddragon.leagueoflegends.com/api/versions.json");
                await File.WriteAllTextAsync(verCache, raw);
                var arr = JsonSerializer.Deserialize<List<string>>(raw);
                if (arr is { Count: > 0 }) return arr[0];
            }
            if (File.Exists(verCache))
            {
                var arr = JsonSerializer.Deserialize<List<string>>(await File.ReadAllTextAsync(verCache));
                if (arr is { Count: > 0 }) return arr[0];
            }
        }
        catch
        {
            if (File.Exists(verCache))
            {
                try
                {
                    var arr = JsonSerializer.Deserialize<List<string>>(await File.ReadAllTextAsync(verCache));
                    if (arr is { Count: > 0 }) return arr[0];
                }
                catch { }
            }
        }
        return Version;
    }

    private async Task<string> LoadJsonCachedAsync(string fileName, string url, bool forceRefresh)
    {
        var path = Path.Combine(_cacheDir, fileName);
        if (!forceRefresh && File.Exists(path) && new FileInfo(path).Length > 100)
        {
            return await File.ReadAllTextAsync(path);
        }
        var raw = await _http.GetStringAsync(url);
        await File.WriteAllTextAsync(path, raw);
        return raw;
    }

    private void IndexChampions(string json)
    {
        ChampionsById.Clear();
        ChampionsByKey.Clear();
        ChampionsByNameLower.Clear();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data)) return;
        foreach (var prop in data.EnumerateObject())
        {
            var el = prop.Value;
            var id = el.GetProperty("id").GetString() ?? prop.Name;
            var keyStr = el.GetProperty("key").GetString() ?? "0";
            var name = el.GetProperty("name").GetString() ?? id;
            var imgFull = el.TryGetProperty("image", out var im) ? (im.GetProperty("full").GetString() ?? "") : "";
            var info = new DdragonChampionInfo { Id = id, Key = keyStr, Name = name, ImageFull = imgFull };
            ChampionsById[id] = info;
            if (int.TryParse(keyStr, out int k)) ChampionsByKey[k] = info;
            ChampionsByNameLower[id.ToLowerInvariant()] = info;
            ChampionsByNameLower[name.ToLowerInvariant()] = info;
            var clean = new string(name.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
            if (!string.IsNullOrEmpty(clean)) ChampionsByNameLower[clean] = info;
        }
    }

    private void IndexItems(string json)
    {
        ItemsById.Clear();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data)) return;
        foreach (var prop in data.EnumerateObject())
        {
            var el = prop.Value;
            var name = el.TryGetProperty("name", out var n) ? (n.GetString() ?? prop.Name) : prop.Name;
            int totalGold = 0;
            if (el.TryGetProperty("gold", out var g) && g.TryGetProperty("total", out var tg))
                totalGold = tg.GetInt32();
            var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (el.TryGetProperty("tags", out var ts) && ts.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in ts.EnumerateArray())
                    if (t.GetString() is string s) tags.Add(s);
            }
            var imgFull = el.TryGetProperty("image", out var im) ? (im.GetProperty("full").GetString() ?? "") : "";
            ItemsById[prop.Name] = new DdragonItemInfo
            {
                Id = prop.Name, Name = name, TotalGold = totalGold, Tags = tags, ImageFull = imgFull
            };
        }
    }

    private void IndexRunes(string json)
    {
        RunesById.Clear();
        using var doc = JsonDocument.Parse(json);
        foreach (var tree in doc.RootElement.EnumerateArray())
        {
            int tid = tree.GetProperty("id").GetInt32();
            string tname = tree.GetProperty("name").GetString() ?? tid.ToString();
            string ticon = tree.TryGetProperty("icon", out var ic) ? (ic.GetString() ?? "") : "";
            RunesById[tid] = (tname, ticon);
            if (!tree.TryGetProperty("slots", out var slots)) continue;
            foreach (var slot in slots.EnumerateArray())
            {
                if (!slot.TryGetProperty("runes", out var runes)) continue;
                foreach (var rune in runes.EnumerateArray())
                {
                    int rid = rune.GetProperty("id").GetInt32();
                    string rname = rune.GetProperty("name").GetString() ?? rid.ToString();
                    string ricon = rune.TryGetProperty("icon", out var ric) ? (ric.GetString() ?? "") : "";
                    RunesById[rid] = (rname, ricon);
                }
            }
        }
    }

    private void IndexSummoners(string json)
    {
        SummonersByKey.Clear();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data)) return;
        foreach (var prop in data.EnumerateObject())
        {
            var el = prop.Value;
            if (el.TryGetProperty("key", out var kEl) && int.TryParse(kEl.GetString(), out int key))
            {
                SummonersByKey[key] = el.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? key.ToString()) : key.ToString();
            }
        }
    }

    public string? ResolveChampionId(object? query)
    {
        if (query is null) return null;
        if (query is int ik) return ik > 0 && ChampionsByKey.TryGetValue(ik, out var c) ? c.Id : null;
        var q = query.ToString()?.Trim() ?? "";
        if (string.IsNullOrEmpty(q) || q == "0" || q == "-1") return null;
        if (int.TryParse(q, out int parsedKey))
            return parsedKey > 0 && ChampionsByKey.TryGetValue(parsedKey, out var c) ? c.Id : null;

        var ql = q.ToLowerInvariant();
        if (ql.StartsWith("game_character_displayname_"))
            q = q["game_character_displayname_".Length..].Trim();
        else if (ql.StartsWith("character_") && ql.EndsWith("_name"))
            q = q["character_".Length..^"_name".Length].Trim();
        else if (ql.StartsWith("game_character_skin_displayname_"))
            q = q["game_character_skin_displayname_".Length..].Trim();

        if (ChampionsById.ContainsKey(q)) return q;
        var low = q.ToLowerInvariant();
        if (ChampionsByNameLower.TryGetValue(low, out var hit)) return hit.Id;
        var clean = new string(low.Where(char.IsLetterOrDigit).ToArray());
        if (ChampionsByNameLower.TryGetValue(clean, out var cleanHit)) return cleanHit.Id;

        var aliases = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["wukong"] = "MonkeyKing",
            ["nunuwillump"] = "Nunu",
            ["nunuewillump"] = "Nunu",
            ["nunuywillump"] = "Nunu",
            ["renataglasc"] = "Renata",
            ["bardo"] = "Bard",
            ["mestreyi"] = "MasterYi",
            ["maestroyi"] = "MasterYi",
            ["drmundo"] = "DrMundo",
            ["fiddlesticks"] = "Fiddlesticks",
        };
        if (aliases.TryGetValue(clean, out var alias)) return alias;

        if (q.Contains('_'))
        {
            foreach (var part in q.Split('_'))
            {
                var pl = part.Trim().ToLowerInvariant();
                if (ChampionsByNameLower.TryGetValue(pl, out var pHit)) return pHit.Id;
            }
        }
        return null;
    }

    public string GetChampionName(string cid) => ChampionsById.TryGetValue(cid, out var info) ? info.Name : cid;
    public string GetItemName(int iid) => ItemsById.TryGetValue(iid.ToString(), out var info) ? info.Name : $"Item {iid}";
    public int GetItemGold(int iid) => ItemsById.TryGetValue(iid.ToString(), out var info) ? info.TotalGold : 0;
    public string GetRuneName(int rid) => RunesById.TryGetValue(rid, out var info) ? info.Name : rid.ToString();
    public string GetSummonerName(int skey) => SummonersByKey.TryGetValue(skey, out var name) ? name : skey.ToString();
    public List<string> GetAllChampionIds() => ChampionsById.Keys.OrderBy(k => ChampionsById[k].Name).ToList();

    private (string Path, string Url)? IconSpec(string kind, string identifier)
    {
        if (kind == "champion" && ChampionsById.TryGetValue(identifier, out var c) && !string.IsNullOrEmpty(c.ImageFull))
        {
            return (Path.Combine(_iconsDir, "champions", Version, c.ImageFull),
                $"https://ddragon.leagueoflegends.com/cdn/{Version}/img/champion/{c.ImageFull}");
        }
        if (kind == "item" && ItemsById.TryGetValue(identifier, out var it) && !string.IsNullOrEmpty(it.ImageFull))
        {
            return (Path.Combine(_iconsDir, "items", Version, it.ImageFull),
                $"https://ddragon.leagueoflegends.com/cdn/{Version}/img/item/{it.ImageFull}");
        }
        if (kind == "rune" && int.TryParse(identifier, out int rid) && RunesById.TryGetValue(rid, out var r) && !string.IsNullOrEmpty(r.IconRel))
        {
            return (Path.Combine(_iconsDir, "runes", $"{rid}.png"),
                $"https://ddragon.leagueoflegends.com/cdn/img/{r.IconRel}");
        }
        return null;
    }

    public ImageSource? GetCachedIcon(string kind, object? identifier)
    {
        if (identifier is null) return null;
        string idStr = identifier.ToString() ?? "";
        if (string.IsNullOrEmpty(idStr)) return null;
        string key = $"{kind}:{Version}:{idStr}";
        if (_imageMemCache.TryGetValue(key, out var cached)) return cached;

        var spec = IconSpec(kind, idStr);
        if (spec == null || !File.Exists(spec.Value.Path) || new FileInfo(spec.Value.Path).Length == 0)
            return null;

        try
        {
            var bmp = LoadFrozenBitmap(spec.Value.Path);
            if (bmp != null) _imageMemCache[key] = bmp;
            return bmp;
        }
        catch { return null; }
    }

    public async Task<int> PrefetchIconsAsync(IEnumerable<string> champIds, IEnumerable<int> itemIds, IEnumerable<int>? runeIds = null)
    {
        var pending = new List<(string MemKey, string DiskPath, string Url)>();
        var seen = new HashSet<string>();

        void Consider(string kind, string id)
        {
            var spec = IconSpec(kind, id);
            if (spec == null) return;
            var (path, url) = spec.Value;
            if (!seen.Add(url) || _failedUrls.ContainsKey(url)) return;
            if (File.Exists(path) && new FileInfo(path).Length > 0)
            {
                GetCachedIcon(kind, id);
                return;
            }
            pending.Add(($"{kind}:{Version}:{id}", path, url));
        }

        foreach (var c in champIds) if (!string.IsNullOrEmpty(c)) Consider("champion", c);
        foreach (var i in itemIds) if (i > 0) Consider("item", i.ToString());
        if (runeIds != null) foreach (var r in runeIds) if (r > 0) Consider("rune", r.ToString());

        if (pending.Count == 0) return 0;

        int downloaded = 0;
        var tasks = pending.Select(async item =>
        {
            await _downloadSlots.WaitAsync();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(item.DiskPath)!);
                var bytes = await _http.GetByteArrayAsync(item.Url);
                await File.WriteAllBytesAsync(item.DiskPath, bytes);
                var bmp = LoadFrozenBitmap(item.DiskPath);
                if (bmp != null) _imageMemCache[item.MemKey] = bmp;
                Interlocked.Increment(ref downloaded);
            }
            catch
            {
                _failedUrls[item.Url] = 1;
            }
            finally
            {
                _downloadSlots.Release();
            }
        });
        await Task.WhenAll(tasks);
        return downloaded;
    }

    private static BitmapImage? LoadFrozenBitmap(string diskPath)
    {
        try
        {
            var bytes = File.ReadAllBytes(diskPath);
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.DecodePixelWidth = 64;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }
}
