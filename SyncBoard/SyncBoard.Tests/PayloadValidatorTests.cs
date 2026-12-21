using SyncBoard.Core.Enums;
using SyncBoard.Core.Protocol;
using SyncBoard.Core.Validation;
using Xunit;

namespace SyncBoard.Tests;

public sealed class PayloadValidatorTests
{
    [Fact]
    public void Validate_ValidStroke_Passes()
    {
        var p = ProtocolJson.ToElement(new { tool = "pen", color = "#4f46e5", lineWidth = 4, points = new[] { 10.0, 20.0, 30.5, 40.5 } });
        Assert.True(PayloadValidator.Validate(MessageType.DrawStroke, p, out var err));
        Assert.Empty(err);
    }

    [Fact]
    public void Validate_StrokeWithOddPointsOrInvalidTool_Fails()
    {
        var odd = ProtocolJson.ToElement(new { tool = "pen", color = "#4f46e5", lineWidth = 4, points = new[] { 1.0, 2.0, 3.0 } });
        Assert.False(PayloadValidator.Validate(MessageType.DrawStroke, odd, out _));

        var badTool = ProtocolJson.ToElement(new { tool = "spray", color = "#4f46e5", lineWidth = 4, points = new[] { 1.0, 2.0 } });
        Assert.False(PayloadValidator.Validate(MessageType.DrawStroke, badTool, out _));
    }

    [Fact]
    public void Validate_StrokeExceedingMaxPoints_Fails()
    {
        var huge = new double[PayloadValidator.MaxStrokeNumbers + 2];
        var p = ProtocolJson.ToElement(new { tool = "pen", color = "#000000", lineWidth = 2, points = huge });
        Assert.False(PayloadValidator.Validate(MessageType.DrawStroke, p, out var err));
        Assert.Contains("too long", err, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_RectangleWithValidAndInvalidFillColor()
    {
        var valid = ProtocolJson.ToElement(new { startX = 10, startY = 20, endX = 100, endY = 80, color = "#1f2937", fillColor = "#4f46e5", lineWidth = 3 });
        Assert.True(PayloadValidator.Validate(MessageType.DrawRectangle, valid, out _));

        var invalidFill = ProtocolJson.ToElement(new { startX = 10, startY = 20, endX = 100, endY = 80, color = "#1f2937", fillColor = "red", lineWidth = 3 });
        Assert.False(PayloadValidator.Validate(MessageType.DrawRectangle, invalidFill, out _));
    }

    [Fact]
    public void Validate_CircleAndLine_RejectOutOfRangeCoordinatesAndWidth()
    {
        var badCoord = ProtocolJson.ToElement(new { startX = 999_999, startY = 0, endX = 10, endY = 10, color = "#111111", lineWidth = 4 });
        Assert.False(PayloadValidator.Validate(MessageType.DrawLine, badCoord, out _));

        var badWidth = ProtocolJson.ToElement(new { startX = 0, startY = 0, endX = 10, endY = 10, color = "#111111", lineWidth = 61 });
        Assert.False(PayloadValidator.Validate(MessageType.DrawCircle, badWidth, out _));
    }

    [Fact]
    public void Validate_AddText_EnforcesLengthAndFontSize()
    {
        var ok = ProtocolJson.ToElement(new { x = 50, y = 50, text = "Hello SyncBoard", color = "#111827", fontSize = 24 });
        Assert.True(PayloadValidator.Validate(MessageType.AddText, ok, out _));

        var empty = ProtocolJson.ToElement(new { x = 50, y = 50, text = "   ", color = "#111827", fontSize = 24 });
        Assert.False(PayloadValidator.Validate(MessageType.AddText, empty, out _));

        var tooLong = ProtocolJson.ToElement(new { x = 50, y = 50, text = new string('a', 501), color = "#111827", fontSize = 24 });
        Assert.False(PayloadValidator.Validate(MessageType.AddText, tooLong, out _));

        var badFont = ProtocolJson.ToElement(new { x = 50, y = 50, text = "hi", color = "#111827", fontSize = 4 });
        Assert.False(PayloadValidator.Validate(MessageType.AddText, badFont, out _));
    }

    [Theory]
    [InlineData("abcd1234", true)]
    [InlineData("msg_1234-abcd", true)]
    [InlineData("short", false)]
    [InlineData("bad chars!!", false)]
    [InlineData(null, false)]
    public void IsValidMessageId_ValidatesFormat(string? id, bool expected)
    {
        Assert.Equal(expected, PayloadValidator.IsValidMessageId(id));
    }

    [Theory]
    [InlineData(MessageType.Undo)]
    [InlineData(MessageType.Redo)]
    [InlineData(MessageType.ClearBoard)]
    public void Validate_ControlBoardOps_AllowNullPayload(MessageType type)
    {
        Assert.True(PayloadValidator.Validate(type, null, out _));
    }
}
