using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Unison.Machine;

/// <summary>What a viewer wants of a computer's screen.</summary>
/// <param name="Monitor">Which monitor, the primary first.</param>
/// <param name="MaxWidth">The widest picture it wants; 0 for the monitor's own size.</param>
/// <param name="MaxFps">The most pictures a second.</param>
/// <param name="MaxHeight">Maximum picture height in pixels, or zero for no height limit.</param>
/// <param name="Adaptive">Allow the Host to reduce resolution under sustained delivery pressure.</param>
public sealed record ScreenRequest(int Monitor = 0, int MaxWidth = 0, int MaxFps = 5, int MaxHeight = 0, bool Adaptive = false);

/// <summary>The picture a stream sends: its size, and the monitor it shows.</summary>
/// <param name="Monitor">The monitor shown.</param>
/// <param name="Width">The picture's width.</param>
/// <param name="Height">The picture's height.</param>
/// <param name="SourceWidth">The monitor's width in pixels.</param>
/// <param name="SourceHeight">The monitor's height in pixels.</param>
/// <param name="Monitors">How many monitors the computer has.</param>
public sealed record ScreenFormat(int Monitor, int Width, int Height, int SourceWidth, int SourceHeight, int Monitors)
{
    /// <summary>Map fractions of the displayed picture to source pixels, including its right and bottom edges.</summary>
    public (int X, int Y) MonitorPoint(double x, double y) =>
        (Math.Max(0, Math.Min((int)(x * SourceWidth), SourceWidth - 1)), Math.Max(0, Math.Min((int)(y * SourceHeight), SourceHeight - 1)));
}

/// <summary>One H.264 access unit from a recording, in Annex B format.</summary>
public sealed record ScreenFrame(long Id, long UtcTicks, byte[] AnnexB);

/// <summary>Where the pointer is, in the watched monitor's pixels.</summary>
public sealed record ScreenCursor(int X, int Y, bool Visible);

/// <summary>What an input event does.</summary>
public enum ScreenInputKind : byte
{
    /// <summary>Moves the pointer to a position of the monitor.</summary>
    Move = 1,

    /// <summary>Presses a mouse button (0 left, 1 right, 2 middle).</summary>
    ButtonDown = 2,

    /// <summary>Releases a mouse button.</summary>
    ButtonUp = 3,

    /// <summary>Turns the wheel, in Windows' units (120 a notch).</summary>
    Wheel = 4,

    /// <summary>Presses a key, by its physical scan code.</summary>
    KeyDown = 5,

    /// <summary>Releases a key.</summary>
    KeyUp = 6,
}

/// <summary>One mouse or keyboard event.</summary>
/// <param name="Kind">What it does.</param>
/// <param name="X">The position's left offset in the monitor's pixels.</param>
/// <param name="Y">The position's top offset.</param>
/// <param name="Value">The button, the wheel's turn or the scan code.</param>
/// <param name="Extended">Whether the scan code is of the extended set.</param>
public sealed record ScreenInput(ScreenInputKind Kind, int X = 0, int Y = 0, int Value = 0, bool Extended = false);

/// <summary>Who controls a computer, as a control connection hears it.</summary>
/// <param name="Mine">Whether this connection does.</param>
/// <param name="Holder">Who does; null when nobody.</param>
/// <param name="Refused">Why the last request to take control was refused.</param>
public sealed record ScreenControlState(bool Mine, string? Holder, string? Refused);

/// <summary>The kinds of message on a screen connection.</summary>
public enum ScreenMessage : byte
{
    /// <summary>Viewer to host: a <see cref="ScreenRequest"/>.</summary>
    Request = 1,

    /// <summary>Viewer to host: WebRTC answer.</summary>
    Answer = 14,

    /// <summary>Host to viewer: a <see cref="ScreenFormat"/>; the picture starts anew.</summary>
    Format = 3,

    /// <summary>Host to viewer: WebRTC offer.</summary>
    Offer = 13,

    /// <summary>Host to viewer, on a control connection: a <see cref="ScreenCursor"/>.</summary>
    Cursor = 5,

    /// <summary>Host to viewer: why there is no picture now, or an empty text when there is again.</summary>
    Waiting = 6,

    /// <summary>Viewer to host, on a control connection: the monitor whose pointer it follows.</summary>
    Follow = 7,

    /// <summary>Viewer to host: takes control, under a name, for one process's windows only when not 0.</summary>
    Take = 8,

    /// <summary>Viewer to host: gives control back; every key and button held is released.</summary>
    Release = 9,

    /// <summary>Viewer to host: a <see cref="ScreenInput"/>.</summary>
    Input = 10,

    /// <summary>Viewer to host: still here. After 2 s of silence the host releases what is held.</summary>
    Alive = 11,

    /// <summary>Host to viewer: a <see cref="ScreenControlState"/>.</summary>
    Control = 12,
}

/// <summary>
/// The binary messages of a screen connection, opened with the handshake line <c>SCREEN {proof}</c>. Each is one byte of
/// <see cref="ScreenMessage"/>, a 32-bit little-endian length, and its content. Video flows over WebRTC.
/// </summary>
public static class ScreenWire
{
    private const int MaxLength = 256 * 1024;

    /// <summary>Writes one message.</summary>
    public static async Task WriteAsync(Stream stream, ScreenMessage kind, byte[] content, CancellationToken cancellation)
    {
        byte[] message = new byte[5 + content.Length];
        message[0] = (byte)kind;
        message[1] = (byte)content.Length;
        message[2] = (byte)(content.Length >> 8);
        message[3] = (byte)(content.Length >> 16);
        message[4] = (byte)(content.Length >> 24);
        Buffer.BlockCopy(content, 0, message, 5, content.Length);
        await stream.WriteAsync(message, 0, message.Length, cancellation).ConfigureAwait(false);
        await stream.FlushAsync(cancellation).ConfigureAwait(false);
    }

    /// <summary>Reads one message.</summary>
    public static async Task<(ScreenMessage Kind, byte[] Content)> ReadAsync(Stream stream, CancellationToken cancellation)
    {
        byte[] head = new byte[5];
        await FillAsync(stream, head, cancellation).ConfigureAwait(false);
        int length = head[1] | (head[2] << 8) | (head[3] << 16) | (head[4] << 24);
        if (length < 0 || length > MaxLength)
            throw new IOException($"A screen message of {length} bytes.");
        byte[] content = new byte[length];
        await FillAsync(stream, content, cancellation).ConfigureAwait(false);
        return ((ScreenMessage)head[0], content);
    }

    private static async Task FillAsync(Stream stream, byte[] buffer, CancellationToken cancellation)
    {
        int filled = 0;
        while (filled < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer, filled, buffer.Length - filled, cancellation).ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException("The screen connection closed.");
            filled += read;
        }
    }

    /// <summary>A request's content.</summary>
    public static byte[] Encode(ScreenRequest request) =>
        Write(writer =>
        {
            writer.Write(request.Monitor);
            writer.Write(request.MaxWidth);
            writer.Write(request.MaxFps);
            writer.Write(request.MaxHeight);
            writer.Write(request.Adaptive);
        });

    /// <summary>A request from its content.</summary>
    public static ScreenRequest DecodeRequest(byte[] content)
    {
        using BinaryReader reader = Reader(content);
        return new ScreenRequest(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadBoolean());
    }

    /// <summary>A format's content.</summary>
    public static byte[] Encode(ScreenFormat format) =>
        Write(writer =>
        {
            writer.Write(format.Monitor);
            writer.Write(format.Width);
            writer.Write(format.Height);
            writer.Write(format.SourceWidth);
            writer.Write(format.SourceHeight);
            writer.Write(format.Monitors);
        });

    /// <summary>A format from its content.</summary>
    public static ScreenFormat DecodeFormat(byte[] content)
    {
        using BinaryReader reader = Reader(content);
        return new ScreenFormat(
            reader.ReadInt32(),
            reader.ReadInt32(),
            reader.ReadInt32(),
            reader.ReadInt32(),
            reader.ReadInt32(),
            reader.ReadInt32()
        );
    }

    /// <summary>A cursor's content.</summary>
    public static byte[] Encode(ScreenCursor cursor) =>
        Write(writer =>
        {
            writer.Write(cursor.X);
            writer.Write(cursor.Y);
            writer.Write(cursor.Visible);
        });

    /// <summary>A cursor from its content.</summary>
    public static ScreenCursor DecodeCursor(byte[] content)
    {
        using BinaryReader reader = Reader(content);
        return new ScreenCursor(reader.ReadInt32(), reader.ReadInt32(), reader.ReadBoolean());
    }

    /// <summary>An input event's content.</summary>
    public static byte[] Encode(ScreenInput input) =>
        Write(writer =>
        {
            writer.Write((byte)input.Kind);
            writer.Write(input.X);
            writer.Write(input.Y);
            writer.Write(input.Value);
            writer.Write(input.Extended);
        });

    /// <summary>An input event from its content.</summary>
    public static ScreenInput DecodeInput(byte[] content)
    {
        using BinaryReader reader = Reader(content);
        return new ScreenInput(
            (ScreenInputKind)reader.ReadByte(),
            reader.ReadInt32(),
            reader.ReadInt32(),
            reader.ReadInt32(),
            reader.ReadBoolean()
        );
    }

    /// <summary>A request to take control: who, and the only process it may act on (0: any).</summary>
    public static byte[] EncodeTake(string name, int onlyProcess) =>
        Write(writer =>
        {
            writer.Write(name);
            writer.Write(onlyProcess);
        });

    /// <summary>A request to take control from its content.</summary>
    public static (string Name, int OnlyProcess) DecodeTake(byte[] content)
    {
        using BinaryReader reader = Reader(content);
        return (reader.ReadString(), reader.ReadInt32());
    }

    /// <summary>A control state's content.</summary>
    public static byte[] Encode(ScreenControlState state) =>
        Write(writer =>
        {
            writer.Write(state.Mine);
            writer.Write(state.Holder ?? "");
            writer.Write(state.Refused ?? "");
        });

    /// <summary>A control state from its content.</summary>
    public static ScreenControlState DecodeControl(byte[] content)
    {
        using BinaryReader reader = Reader(content);
        bool mine = reader.ReadBoolean();
        string holder = reader.ReadString();
        string refused = reader.ReadString();
        return new ScreenControlState(mine, holder.Length > 0 ? holder : null, refused.Length > 0 ? refused : null);
    }

    /// <summary>A waiting message's content.</summary>
    public static byte[] EncodeWaiting(string why) => Encoding.UTF8.GetBytes(why);

    /// <summary>Why there is no picture; empty when there is.</summary>
    public static string DecodeWaiting(byte[] content) => Encoding.UTF8.GetString(content);

    private static byte[] Write(Action<BinaryWriter> write)
    {
        using MemoryStream memory = new();
        using (BinaryWriter writer = new(memory))
            write(writer);
        return memory.ToArray();
    }

    private static BinaryReader Reader(byte[] content) => new(new MemoryStream(content));
}
