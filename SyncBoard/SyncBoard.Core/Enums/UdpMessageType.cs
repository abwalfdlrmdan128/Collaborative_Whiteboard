namespace SyncBoard.Core.Enums;

public enum UdpMessageType
{
    Register,        // client -> server: bind my UDP endpoint to my authenticated TCP session
    RegisterAck,     // server -> client
    CursorMove,
    CursorLeave,
    DrawingPreview,  // transient preview of an in-progress stroke/shape (phase: start | move | end)
    UserPresence     // heartbeat + active/idle state
}
