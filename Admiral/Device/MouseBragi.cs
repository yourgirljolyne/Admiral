using System.Buffers.Binary;

namespace Admiral;

/// <summary>
/// The CORSAIR SCIMITAR ELITE WIRELESS SE over its USB cable. It speaks the older Bragi protocol (v1): no sessions,
/// packet <c>08 cmd args</c>, reply <c>00 cmd status data</c>. The file system is the same as the keyboard's
/// (profile list 15, profile, assignments, key mappings, action files).
/// </summary>
/// <remarks>
/// SignalRGB drives the mouse at the same time (lighting on handle 0, the buttons endpoint on handle 1), and v1 replies
/// don't say whose command they answer. So this uses its own handle (2), never trusts a write reply (it only reads),
/// takes a file size only from a successful describe, and reads every file twice: a reply meant for SignalRGB can't
/// produce the same wrong file twice. SignalRGB never sends the read command to this mouse, so read replies are ours.
/// </remarks>
internal sealed class MouseBragi : IDisposable
{
    public const ushort PidScimitarSE = 0x2B22;
    public const ushort UsagePage = 0xFF42, CommandUsage = 0x01, NotifyUsage = 0x02;
    public const ushort PropOperatingMode = 3;
    public const uint ModeSelfOperated = 1, ModeHostControlled = 2;

    private const byte Wired = 0x08, Handle = 2;
    private const byte CmdGet = 2, CmdClose = 5, CmdRead = 8, CmdDescribe = 9, CmdOpen = 0x0D;
    private const byte StatusSuccess = 0, StatusHandleBusy = 3;

    private readonly HidDevice _dev;
    private readonly SemaphoreSlim _lock = new(1, 1);
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMilliseconds(1500);

    private MouseBragi(HidDevice dev) { _dev = dev; }

    public static MouseBragi? Open() =>
        HidDevice.Open(Bragi.Vid, PidScimitarSE, UsagePage, CommandUsage) is { } d ? new MouseBragi(d) : null;

    /// <summary>A property value, or null if no believable reply came.</summary>
    public async Task<uint?> GetPropertyAsync(ushort id)
    {
        var r = await CommandAsync(CmdGet, [(byte)id, (byte)(id >> 8)]);
        return r[2] == StatusSuccess && r.Length >= 7 ? BinaryPrimitives.ReadUInt32LittleEndian(r.AsSpan(3)) : null;
    }

    /// <summary>
    /// The mouse's operating mode, read twice: both answers must agree and be a real mode (1 or 2). SignalRGB's own
    /// property reads (battery state and so on) can answer in between and look like a mode; two in a row won't.
    /// </summary>
    public async Task<uint?> GetModeAsync()
    {
        var a = await GetPropertyAsync(PropOperatingMode);
        var b = await GetPropertyAsync(PropOperatingMode);
        return a == b && a is ModeSelfOperated or ModeHostControlled ? a : null;
    }

    /// <summary>Reads a whole file, or null if it doesn't exist. Holds <see cref="MouseLock"/>.</summary>
    public async Task<byte[]?> ReadFileAsync(ushort fileId)
    {
        using var held = await MouseLock.AcquireAsync();
        byte[]? last = null;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            var d = await ReadOnceAsync(fileId);
            if (d == null) return null;
            if (last != null && d.AsSpan().SequenceEqual(last)) return d;
            last = d;
        }
        throw new BragiException($"mouse file {fileId}: two reads never matched");
    }

    private async Task<byte[]?> ReadOnceAsync(ushort fileId)
    {
        byte[] open = [Handle, (byte)fileId, (byte)(fileId >> 8)];
        var o = await CommandAsync(CmdOpen, open);
        if (o[2] == StatusHandleBusy)
        {
            // Left open (by us, after a crash): close it and try once more.
            await CloseAsync();
            o = await CommandAsync(CmdOpen, open);
        }
        if (o[2] != StatusSuccess) return null;
        try
        {
            var d = await CommandAsync(CmdDescribe, [Handle, 0], r => r[2] == StatusSuccess);
            int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(5, 4));
            if (size > 64 * 1024) throw new BragiException($"mouse file {fileId}: unbelievable size {size}");
            var result = new List<byte>(size);
            while (result.Count < size)
            {
                var c = await CommandAsync(CmdRead, [Handle]);
                if (c[2] != StatusSuccess) throw new BragiException($"mouse file {fileId}: read failed ({c[2]})");
                result.AddRange(c.Skip(3).Take(size - result.Count));
            }
            return result.ToArray();
        }
        finally { await CloseAsync(); }
    }

    private async Task CloseAsync()
    {
        try { await CommandAsync(CmdClose, [1, Handle]); } catch (BragiException) { /* best effort */ }
    }

    /// <summary>Sends <c>08 cmd args</c> and returns the first reply echoing the command (and passing <paramref name="accept"/>).</summary>
    private async Task<byte[]> CommandAsync(byte cmd, byte[] args, Func<byte[], bool>? accept = null)
    {
        await _lock.WaitAsync();
        try
        {
            var pkt = new byte[2 + args.Length];
            pkt[0] = Wired;
            pkt[1] = cmd;
            args.CopyTo(pkt, 2);
            _dev.FlushInput();
            using var cts = new CancellationTokenSource(Timeout);
            await _dev.WriteAsync(pkt, cts.Token);
            while (true)
            {
                var r = await _dev.ReadAsync(cts.Token);
                if (r.Length > 2 && r[1] == cmd && (accept == null || accept(r))) return r;
            }
        }
        catch (OperationCanceledException) { throw new BragiException($"mouse command {cmd} timed out"); }
        finally { _lock.Release(); }
    }

    public void Dispose() { _dev.Dispose(); _lock.Dispose(); }
}
