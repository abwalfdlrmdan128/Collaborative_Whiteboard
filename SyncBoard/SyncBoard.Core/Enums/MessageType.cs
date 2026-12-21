namespace SyncBoard.Core.Enums;

/// <summary>Message types carried inside a TCP <see cref="Protocol.Envelope"/>.</summary>
public enum MessageType
{
    // ----- client -> server (control) -----
    Auth,
    Ping,
    Leave,
    RequestState,

    // ----- client -> server (committed drawing operations, relayed to the whole room) -----
    DrawStroke,      // a finished freehand stroke (pen / eraser)
    DrawLine,
    DrawRectangle,
    DrawCircle,
    AddText,
    ClearBoard,
    Undo,
    Redo,

    // ----- server -> client -----
    AuthOk,
    AuthFail,
    Pong,
    BoardState,        // chunked full board state (sent right after AuthOk / on RequestState)
    OperationAck,      // "your operation was committed with this sequence number"
    OperationRejected,
    UserJoined,
    UserLeft,
    Error
}

public static class MessageTypeExtensions
{
    /// <summary>True for operations that are committed to the room log (sequenced + persisted).</summary>
    public static bool IsDrawingOperation(this MessageType t) => t switch
    {
        MessageType.DrawStroke or MessageType.DrawLine or MessageType.DrawRectangle or
        MessageType.DrawCircle or MessageType.AddText or MessageType.ClearBoard or
        MessageType.Undo or MessageType.Redo => true,
        _ => false
    };

    /// <summary>True for operations that add a drawable element (as opposed to Clear/Undo/Redo).</summary>
    public static bool IsDrawableElement(this MessageType t) => t switch
    {
        MessageType.DrawStroke or MessageType.DrawLine or MessageType.DrawRectangle or
        MessageType.DrawCircle or MessageType.AddText => true,
        _ => false
    };
}
