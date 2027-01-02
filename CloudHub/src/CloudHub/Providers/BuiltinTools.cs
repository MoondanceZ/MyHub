using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CloudHub.Models;

namespace CloudHub.Providers;

public sealed class BuiltinTools
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = TimeSpan.FromSeconds(8) };

    public static JsonArray GetToolDefinitions() =>
        JsonNode.Parse("""
        [
          {
            "type": "function",
            "function": {
              "name": "get_current_time",
              "description": "获取当前北京时间、日期和星期。",
              "parameters": { "type": "object", "properties": {} }
            }
          },
          {
            "type": "function",
            "function": {
              "name": "get_weather",
              "description": "查询实时天气和未来3天预报。不填城市名时默认查询用户所在城市。",
              "parameters": {
                "type": "object",
                "properties": {
                  "city": { "type": "string", "description": "可选，城市中文或英文名称，例如北京、上海、深圳、成都" }
                }
              }
            }
          },
          {
            "type": "function",
            "function": {
              "name": "control_device",
              "description": "控制用户的 ESP32 桌面屏设备，支持调节音量、屏幕亮度、或设置倒计时提醒。",
              "parameters": {
                "type": "object",
                "properties": {
                  "action": {
                    "type": "string",
                    "enum": ["set_volume", "set_brightness", "set_timer"],
                    "description": "set_volume: 音量(0-100); set_brightness: 屏幕亮度(10-100); set_timer: 倒计时秒数(正整数)"
                  },
                  "value": { "type": "string", "description": "数值，例如 60 或 300" },
                  "label": { "type": "string", "description": "可选提醒文案，例如 喝水 / 番茄钟结束" }
                },
                "required": ["action", "value"]
              }
            }
          }
        ]
        """)!.AsArray();

    public async Task<(string ResultJson, DeviceControlCommand? Control)> ExecuteAsync(
        ChatToolCall call,
        AiSettings settings,
        CancellationToken ct)
    {
        try
        {
            var args = string.IsNullOrWhiteSpace(call.ArgumentsJson)
                ? new JsonObject()
                : JsonNode.Parse(call.ArgumentsJson)?.AsObject() ?? new JsonObject();

            return call.Name switch
            {
                "get_current_time" => (GetCurrentTimeJson(), null),
                "get_weather" => (await GetWeatherJsonAsync(args["city"]?.GetValue<string>(), settings, ct), null),
                "control_device" => HandleControlDevice(args),
                _ => (JsonSerializer.Serialize(new { ok = false, error = $"未知工具: {call.Name}" }), null)
            };
        }
        catch (Exception ex)
        {
            return (JsonSerializer.Serialize(new { ok = false, error = ex.Message }), null);
        }
    }

    private static string GetCurrentTimeJson()
    {
        var beijing = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8));
        string[] weekdays = ["星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六"];
        return JsonSerializer.Serialize(new
        {
            ok = true,
            timezone = "Asia/Shanghai",
            date = beijing.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            time = beijing.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            weekday = weekdays[(int)beijing.DayOfWeek]
        });
    }

    private static (string, DeviceControlCommand?) HandleControlDevice(JsonObject args)
    {
        var action = (args["action"]?.GetValue<string>() ?? "").Trim();
        var value = (args["value"]?.ToString() ?? "").Trim();
        var label = (args["label"]?.GetValue<string>() ?? "").Trim();

        if (action is not ("set_volume" or "set_brightness" or "set_timer"))
            return (JsonSerializer.Serialize(new { ok = false, error = "不支持的操作" }), null);

        if (!int.TryParse(value, out var num))
            return (JsonSerializer.Serialize(new { ok = false, error = "参数必须是整数" }), null);

        num = action switch
        {
            "set_volume" => Math.Clamp(num, 0, 100),
            "set_brightness" => Math.Clamp(num, 10, 100),
            "set_timer" => Math.Clamp(num, 5, 86400),
            _ => num
        };

        var cmd = new DeviceControlCommand(action, num.ToString(CultureInfo.InvariantCulture), label);
        return (JsonSerializer.Serialize(new { ok = true, dispatched = true, action, value = num, label }), cmd);
    }

    private static async Task<string> GetWeatherJsonAsync(string? city, AiSettings settings, CancellationToken ct)
    {
        string targetCity = string.IsNullOrWhiteSpace(city) ? settings.DefaultCity : city.Trim();
        double lat = settings.DefaultLat;
        double lon = settings.DefaultLon;

        if (!string.IsNullOrWhiteSpace(city) && !targetCity.Equals(settings.DefaultCity, StringComparison.OrdinalIgnoreCase))
        {
            var geoUrl = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(targetCity)}&count=1&language=zh&format=json";
            using var geoResp = await Http.GetAsync(geoUrl, ct);
            if (geoResp.IsSuccessStatusCode)
            {
                var geoNode = JsonNode.Parse(await geoResp.Content.ReadAsStringAsync(ct));
                var first = geoNode?["results"] is JsonArray { Count: > 0 } results ? results[0] : null;
                if (first != null)
                {
                    lat = first["latitude"]?.GetValue<double>() ?? lat;
                    lon = first["longitude"]?.GetValue<double>() ?? lon;
                    targetCity = first["name"]?.GetValue<string>() ?? targetCity;
                }
            }
        }

        var url = string.Create(CultureInfo.InvariantCulture,
            $"https://api.open-meteo.com/v1/forecast?latitude={lat:F5}&longitude={lon:F5}&current=temperature_2m,relative_humidity_2m,weather_code,wind_speed_10m&daily=weather_code,temperature_2m_max,temperature_2m_min&timezone=Asia%2FShanghai&forecast_days=3");
        using var resp = await Http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        var root = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
        var cur = root?["current"];
        var daily = root?["daily"];

        var days = new List<object>();
        if (daily?["time"] is JsonArray dates)
        {
            for (int i = 0; i < dates.Count; i++)
            {
                days.Add(new
                {
                    date = dates[i]?.GetValue<string>(),
                    weather = WeatherCodeText(daily["weather_code"]?[i]?.GetValue<int>() ?? -1),
                    minC = daily["temperature_2m_min"]?[i]?.GetValue<double>(),
                    maxC = daily["temperature_2m_max"]?[i]?.GetValue<double>()
                });
            }
        }

        return JsonSerializer.Serialize(new
        {
            ok = true,
            city = targetCity,
            current = new
            {
                tempC = cur?["temperature_2m"]?.GetValue<double>(),
                humidityPct = cur?["relative_humidity_2m"]?.GetValue<double>(),
                windKmh = cur?["wind_speed_10m"]?.GetValue<double>(),
                weather = WeatherCodeText(cur?["weather_code"]?.GetValue<int>() ?? -1)
            },
            forecast = days
        });
    }

    private static string WeatherCodeText(int code) => code switch
    {
        0 => "晴",
        1 or 2 => "多云",
        3 => "阴",
        45 or 48 => "雾",
        51 or 53 or 55 => "毛毛雨",
        61 or 63 or 65 => "雨",
        71 or 73 or 75 => "雪",
        80 or 81 or 82 => "阵雨",
        95 or 96 or 99 => "雷阵雨",
        _ => "未知"
    };
}
