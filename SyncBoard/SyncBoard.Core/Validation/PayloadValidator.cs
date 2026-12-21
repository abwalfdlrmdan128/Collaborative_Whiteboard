using System.Text.Json;
using System.Text.RegularExpressions;
using SyncBoard.Core.Enums;

namespace SyncBoard.Core.Validation;

/// <summary>Validates client-supplied operation payloads. The server never forwards a payload it has not validated.</summary>
public static partial class PayloadValidator
{
    public const double MaxCoordinate = 10_000;
    public const int MaxStrokeNumbers = 10_000;   // 5000 points
    public const int MaxTextLength = 500;

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")] private static partial Regex ColorRegex();
    [GeneratedRegex("^[A-Za-z0-9_-]{8,64}$")] private static partial Regex MessageIdRegex();

    public static bool IsValidMessageId(string? id) => id != null && MessageIdRegex().IsMatch(id);

    public static bool Validate(MessageType type, JsonElement? payload, out string error)
    {
        error = string.Empty;
        switch (type)
        {
            case MessageType.ClearBoard:
            case MessageType.Undo:
            case MessageType.Redo:
                return true;                                // payload ignored; the server resolves the effect

            case MessageType.DrawLine:
            case MessageType.DrawRectangle:
            case MessageType.DrawCircle:
                return RequireObject(payload, out var p, out error)
                       && Coord(p, "startX", out error) && Coord(p, "startY", out error)
                       && Coord(p, "endX", out error) && Coord(p, "endY", out error)
                       && Color(p, "color", out error) && Width(p, out error)
                       && OptionalColor(p, "fillColor", out error);

            case MessageType.DrawStroke:
                if (!RequireObject(payload, out p, out error)) return false;
                if (!Color(p, "color", out error) || !Width(p, out error)) return false;
                if (p.TryGetProperty("tool", out var tool) &&
                    !(tool.ValueKind == JsonValueKind.String && (tool.GetString() is "pen" or "eraser")))
                { error = "tool must be 'pen' or 'eraser'."; return false; }
                if (!p.TryGetProperty("points", out var pts) || pts.ValueKind != JsonValueKind.Array)
                { error = "points array required."; return false; }
                int count = 0;
                foreach (var n in pts.EnumerateArray())
                {
                    if (n.ValueKind != JsonValueKind.Number || !n.TryGetDouble(out var d) || Math.Abs(d) > MaxCoordinate)
                    { error = "invalid point value."; return false; }
                    if (++count > MaxStrokeNumbers) { error = "stroke too long."; return false; }
                }
                if (count < 2 || count % 2 != 0) { error = "points must contain x,y pairs."; return false; }
                return true;

            case MessageType.AddText:
                if (!RequireObject(payload, out p, out error)) return false;
                if (!Coord(p, "x", out error) || !Coord(p, "y", out error) || !Color(p, "color", out error)) return false;
                if (!p.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(text.GetString()) || text.GetString()!.Length > MaxTextLength)
                { error = $"text required (max {MaxTextLength} chars)."; return false; }
                if (!p.TryGetProperty("fontSize", out var fs) || !fs.TryGetDouble(out var f) || f < 8 || f > 200)
                { error = "fontSize must be 8..200."; return false; }
                return true;

            default:
                error = "Unsupported operation type.";
                return false;
        }
    }

    private static bool RequireObject(JsonElement? payload, out JsonElement obj, out string error)
    {
        error = string.Empty;
        obj = default;
        if (payload is not { ValueKind: JsonValueKind.Object } o) { error = "payload object required."; return false; }
        obj = o;
        return true;
    }

    private static bool Coord(JsonElement p, string name, out string error)
    {
        error = string.Empty;
        if (p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number &&
            v.TryGetDouble(out var d) && Math.Abs(d) <= MaxCoordinate) return true;
        error = $"{name} must be a number within ±{MaxCoordinate}.";
        return false;
    }

    private static bool Color(JsonElement p, string name, out string error)
    {
        error = string.Empty;
        if (p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String &&
            v.GetString() is { } s && ColorRegex().IsMatch(s)) return true;
        error = $"{name} must be a #RRGGBB color.";
        return false;
    }

    private static bool OptionalColor(JsonElement p, string name, out string error)
    {
        error = string.Empty;
        if (!p.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return true;
        return Color(p, name, out error);
    }

    private static bool Width(JsonElement p, out string error)
    {
        error = string.Empty;
        if (p.TryGetProperty("lineWidth", out var v) && v.ValueKind == JsonValueKind.Number &&
            v.TryGetDouble(out var d) && d >= 1 && d <= 60) return true;
        error = "lineWidth must be 1..60.";
        return false;
    }

    /// <summary>UDP preview fields use the same bounds.</summary>
    public static bool IsValidColor(string? c) => c != null && ColorRegex().IsMatch(c);
}
