using AwAUI.Svg;
using AwAUI.UI;

using System.Text;

namespace DeskHub;

internal static class Visuals
{
    static readonly Dictionary<string, SvgDocument> Cache = [];
    static readonly Dictionary<(bool, bool, bool), SvgDocument> WaveCache = [];
    static readonly SvgDocument MarkDoc = SvgDocument.Parse(
        "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 32 32' preserveAspectRatio='none'>" +
        "<path fill='#0054cc' d='M1 22L16 14L31 22L16 30Z'/>" +
        "<path stroke='#e5f2ff' stroke-width='1.6' fill='#117bff' d='M0 16L16 8L32 16L16 24Z'/>" +
        "<path stroke='#e5f2ff' stroke-width='1.6' fill='#2cbaff' d='M0 9L16 1L32 9L16 17Z'/></svg>");
    internal const string Ink = "#142844", Blue = "#1965f9", Mint = "#08bc73";
    internal static Div Box(string css, params Node[] nodes) => new() { Class = css, Children = [.. nodes] };
    internal static Text T(string value, string css = "") => new(value) { Class = css };
    internal static Div Space() => Box("grow");
    internal static Div Click(string css, Action action, params Node[] children) => new()
    {
        Class = "click " + css,
        Children = [.. children],
        TabIndex = 0,
        OnClick = e => { e.StopPropagation(); action(); },
        OnKeyDown = e => { if (e.Key is "Enter" or " ") { e.PreventDefault(); e.StopPropagation(); action(); } }
    };
    internal static Div Dot(string color) => new() { Class = "dot", Style = $"background-color:{color}" };
    internal static Div Status(string text, string color) => Box("row status", Dot(color), T(text));
    internal static Svg Art(string name, int size = 20, string color = Ink)
    {
        string key = name + color;
        if (!Cache.TryGetValue(key, out var doc))
            Cache[key] = doc = SvgDocument.Parse(Assets.Read("Assets." + name + ".svg").Replace("currentColor", color));
        return new Svg(doc) { Style = $"width:{size}px;height:{size}px;flex-shrink:0" };
    }
    internal static Svg Mark() => new(MarkDoc) { Style = "width:30px;height:30px" };
    internal static Svg Vector(int w, int h, string content, string style) =>
        new(SvgDocument.Parse($"<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 {w} {h}' preserveAspectRatio='none'>{content}</svg>")) { Style = style };
    internal static Svg Trace(Monitoring.Reading[] data, int metric, string color, double limit, string style, bool large = false, bool dark = false)
    {
        const int w = 600, h = 200;
        var svg = new StringBuilder($"<defs><linearGradient id='fade' x1='0%' y1='0%' x2='0%' y2='100%'><stop offset='0%' stop-color='{color}' stop-opacity='.36'/><stop offset='100%' stop-color='{color}' stop-opacity='.04'/></linearGradient></defs>");
        if (large)
        {
            string hGrid = dark ? "#24242a" : "#dde8f6", vGrid = dark ? "#1c1c21" : "#e9effa";
            for (int y = 4; y <= 196; y += 48) svg.Append($"<path stroke='{hGrid}' stroke-width='1' d='M0 {y}H600'/>");
            for (int x = 0; x <= 600; x += 100) svg.Append($"<path stroke='{vGrid}' stroke-width='1' d='M{x} 4V196'/>");
        }
        int start = -1, last = 0;
        var line = new StringBuilder();
        void Finish()
        {
            if (start < 0) return;
            if (last > start) svg.Append($"<path fill='url(#fade)' d='{line} V200 H{start}Z'/><path fill='none' stroke='{color}' stroke-width='{(large ? 3 : 7)}' stroke-linecap='round' stroke-linejoin='round' d='{line}'/>");
            start = -1;
            line.Clear();
        }
        double span = data.Length < 2 ? 1 : Math.Max(.01, (data[^1].Time - data[0].Time).TotalSeconds);
        for (int j = 0; j < data.Length; j++)
        {
            if (data[j].Value(metric) is not double v) { Finish(); continue; }
            if (j > 0 && (data[j].Time - data[j - 1].Time).TotalSeconds > 3) Finish();
            int x = data.Length == 1 ? 594 : (int)Math.Round(4 + 590 * Math.Clamp((data[j].Time - data[0].Time).TotalSeconds / span, 0, 1));
            int y = (int)Math.Round(196 - 192 * Math.Clamp(v / limit, 0, 1));
            line.Append(start < 0 ? "M" : " L").Append(x).Append(' ').Append(y);
            if (start < 0) start = x;
            last = x;
            if (j == data.Length - 1) svg.Append($"<circle cx='{x}' cy='{y}' r='{(large ? 4 : 8)}' fill='{color}'/>");
        }
        Finish();
        return Vector(w, h, svg.ToString(), style);
    }

    internal static Svg Wave(bool enabled, bool mini = false, bool dark = false)
    {
        var key = (enabled, mini, dark);
        if (!WaveCache.TryGetValue(key, out var doc))
        {
            int count = mini ? 18 : 64;
            var bars = new StringBuilder("<defs><linearGradient id='w' x1='0%' y1='0%' x2='0%' y2='100%'><stop offset='0%' stop-color='#1662ff'/><stop offset='100%' stop-color='#7dcaff'/></linearGradient></defs>");
            for (int i = 0; i < count; i++)
            {
                int h = !enabled ? 5 : 6 + (int)((mini ? 38 : 25) * Math.Pow(Math.Abs(Math.Sin(i * .275)), 3) * (.55 + .45 * Math.Abs(Math.Sin(i * 4.3))));
                bars.Append($"<rect x='{i * 10}' y='{(50 - h) / (mini ? 1 : 2)}' width='5' height='{h}' rx='2.5' fill='{(!enabled ? (dark ? "#32323a" : "#c3cee2") : mini ? "url(#w)" : "#2064ff")}'/>");
            }
            doc = SvgDocument.Parse($"<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 {count * 10} 50' preserveAspectRatio='none'>{bars}</svg>");
            WaveCache[key] = doc;
        }
        return new(doc) { Style = "width:100%;height:41px" };
    }
}

