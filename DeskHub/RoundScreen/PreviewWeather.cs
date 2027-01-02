using System.Runtime.InteropServices;
using System.Text.Json;

namespace DeskHub;

// Request Tencent weather (with automatic IP geolocation when city is blank,
// and Open-Meteo fallback) while a weather preview view is in use.
internal sealed class PreviewWeather(bool verify)
{
    const string IpCityUrl = "https://r.inews.qq.com/api/ip2city";

    [DllImport("DeskHub.Panel.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    static extern IntPtr ForecastUrl();
    [DllImport("DeskHub.Panel.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    static extern int WeatherSize();
    [DllImport("DeskHub.Panel.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    static extern int UpdateWeather([MarshalAs(UnmanagedType.LPUTF8Str)] string? json, uint now, [In, Out] byte[] snapshot, int size);
    [DllImport("DeskHub.Panel.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    static extern int UpdateWeatherCity([MarshalAs(UnmanagedType.LPUTF8Str)] string? json,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? cityDisplay, uint now, [In, Out] byte[] snapshot, int size);

    static readonly HttpClient Client = CreateClient();

    static HttpClient CreateClient()
    {
        var c = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(8),
            MaxResponseContentBufferSize = 65536
        };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) DeskHub/1.0");
        return c;
    }

    readonly byte[] snapshot = new byte[WeatherSize()];
    Task<(string? Json, string CityDisplay)>? pending;
    long next;
    int locationEpoch;
    int pendingEpoch;

    string cfgProvince = "";
    string cfgCity = "";
    string cfgCounty = "";
    string ipProvince = "";
    string ipCity = "";
    string ipCounty = "";
    long ipCachedAt;

    internal string ResolvedCityDisplay { get; private set; } = "";
    internal string ResolvedProvince => ipProvince;
    internal string ResolvedCity => ipCity;
    internal string ResolvedCounty => ipCounty;

    internal static (string Province, string City, string County, string Display) NormalizeLocation(string? province, string? city, string? county)
    {
        static string Clean(string? s) => (s ?? "").Trim();
        static string StripSuffix(string s, params string[] suffixes)
        {
            foreach (var suf in suffixes)
                if (s.Length > suf.Length && s.EndsWith(suf, StringComparison.Ordinal))
                    return s[..^suf.Length];
            return s;
        }

        string p = StripSuffix(Clean(province), "壮族自治区", "维吾尔自治区", "回族自治区", "自治区", "特别行政区", "省", "市");
        string c = StripSuffix(Clean(city), "市", "地区", "自治州");
        string k = Clean(county);
        if (c.Length == 0 && p.Length > 0) c = p;

        string display;
        if (k.Length > 0)
        {
            if (k.EndsWith("区", StringComparison.Ordinal) && c.Length > 0 &&
                !string.Equals(c, k, StringComparison.Ordinal) && !k.StartsWith(c, StringComparison.Ordinal))
                display = c + k;
            else
                display = k;
        }
        else if (c.Length > 0) display = c;
        else display = p;

        return (p, c, k, display);
    }

    internal void SetLocation(string? province, string? city, string? county, bool force = false)
    {
        var (p, c, k, display) = NormalizeLocation(province, city, county);
        if (!force && p == cfgProvince && c == cfgCity && k == cfgCounty) return;
        cfgProvince = p;
        cfgCity = c;
        cfgCounty = k;
        if (display.Length > 0) ResolvedCityDisplay = display;
        else ipCachedAt = 0;
        locationEpoch++;
        pending = null;
        next = 0;
    }

    internal async Task<(string Province, string City, string County, string Display)?> DetectIpLocationAsync()
    {
        try
        {
            string ipJson = await Client.GetStringAsync(IpCityUrl).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(ipJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("ret", out var retEl) && retEl.GetInt32() == 0)
            {
                string rp = root.TryGetProperty("province", out var pe) ? pe.GetString() ?? "" : "";
                string rc = root.TryGetProperty("city", out var ce) ? ce.GetString() ?? "" : "";
                string rk = root.TryGetProperty("district", out var de) ? de.GetString() ?? "" : "";
                var norm = NormalizeLocation(rp, rc, rk);
                if (norm.Province.Length > 0 || norm.City.Length > 0)
                {
                    ipProvince = norm.Province;
                    ipCity = norm.City;
                    ipCounty = norm.County;
                    ipCachedAt = Environment.TickCount64;
                    if (cfgProvince.Length == 0 && cfgCity.Length == 0 && cfgCounty.Length == 0 && norm.Display.Length > 0)
                        ResolvedCityDisplay = norm.Display;
                    return norm;
                }
            }
        }
        catch { }
        return ipProvince.Length > 0 || ipCity.Length > 0
            ? NormalizeLocation(ipProvince, ipCity, ipCounty)
            : null;
    }

    internal static async Task<string?> Download()
    {
        try
        {
            var (json, _) = await DownloadTencentOrFallback("", "", "", "", "", "", 0).ConfigureAwait(false);
            return json;
        }
        catch { return null; }
    }

    static async Task<(string? Json, string CityDisplay)> DownloadTencentOrFallback(
        string cfgP, string cfgC, string cfgK,
        string cachedIpP, string cachedIpC, string cachedIpK, long cachedIpAt,
        Action<string, string, string>? onIpResolved = null)
    {
        string p = cfgP, c = cfgC, k = cfgK;
        if (p.Length == 0 && c.Length == 0 && k.Length == 0)
        {
            bool cacheValid = (cachedIpP.Length > 0 || cachedIpC.Length > 0) &&
                              cachedIpAt > 0 && Environment.TickCount64 - cachedIpAt < 21_600_000;
            if (cacheValid)
            {
                p = cachedIpP; c = cachedIpC; k = cachedIpK;
            }
            else
            {
                try
                {
                    string ipJson = await Client.GetStringAsync(IpCityUrl).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(ipJson);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("ret", out var retEl) && retEl.GetInt32() == 0)
                    {
                        string rp = root.TryGetProperty("province", out var pe) ? pe.GetString() ?? "" : "";
                        string rc = root.TryGetProperty("city", out var ce) ? ce.GetString() ?? "" : "";
                        string rk = root.TryGetProperty("district", out var de) ? de.GetString() ?? "" : "";
                        var norm = NormalizeLocation(rp, rc, rk);
                        if (norm.Province.Length > 0 || norm.City.Length > 0)
                        {
                            p = norm.Province; c = norm.City; k = norm.County;
                            onIpResolved?.Invoke(p, c, k);
                        }
                    }
                }
                catch { }
                if (p.Length == 0 && c.Length == 0 && (cachedIpP.Length > 0 || cachedIpC.Length > 0))
                {
                    p = cachedIpP; c = cachedIpC; k = cachedIpK;
                }
            }
        }

        var (_, _, _, display) = NormalizeLocation(p, c, k);
        if (p.Length > 0 || c.Length > 0)
        {
            try
            {
                string url = $"https://wis.qq.com/weather/common?source=pc&weather_type=observe|forecast_1h|forecast_24h|alarm|air|rise&province={Uri.EscapeDataString(p)}&city={Uri.EscapeDataString(c)}&county={Uri.EscapeDataString(k)}";
                string json = await Client.GetStringAsync(url).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(json) && json.Contains("\"observe\"", StringComparison.Ordinal))
                    return (json, display);
            }
            catch { }
        }

        // Fallback to Open-Meteo if Tencent endpoint is unavailable
        try
        {
            string fallback = await Client.GetStringAsync(Marshal.PtrToStringUTF8(ForecastUrl())!).ConfigureAwait(false);
            return (fallback, display);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            return (null, display);
        }
    }

    internal byte[] Current(uint now)
    {
        if (pending is { IsCompleted: true })
        {
            var (json, display) = pending.GetAwaiter().GetResult();
            int epoch = pendingEpoch;
            pending = null;
            if (epoch == locationEpoch)
            {
                if (display.Length > 0) ResolvedCityDisplay = display;
                bool ok = UpdateWeatherCity(json, display, now, snapshot, snapshot.Length) == 1;
                next = Environment.TickCount64 + (ok ? 900_000 : 120_000);
            }
        }
        if (!verify && pending == null && Environment.TickCount64 >= next)
        {
            pendingEpoch = locationEpoch;
            pending = DownloadTencentOrFallback(
                cfgProvince, cfgCity, cfgCounty,
                ipProvince, ipCity, ipCounty, ipCachedAt,
                (p, c, k) => { ipProvince = p; ipCity = c; ipCounty = k; ipCachedAt = Environment.TickCount64; });
        }
        return snapshot;
    }

    internal bool LoadExample(string? json, uint now, string? cityDisplay = null) =>
        verify && (cityDisplay == null
            ? UpdateWeather(json, now, snapshot, snapshot.Length) == 1
            : UpdateWeatherCity(json, cityDisplay, now, snapshot, snapshot.Length) == 1);
}
