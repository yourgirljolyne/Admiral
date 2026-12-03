using System.Buffers.Binary;

namespace Admiral;

/// <summary>One mouse button's stored action, as the mouse itself would play it.</summary>
internal sealed record MouseButton(byte Id, KeyAction Action, ushort FileId);

/// <summary>
/// Reads the SCIMITAR's own button assignments (what it plays by itself when nothing drives it). Read-only.
/// Same layout as the keyboard (see KeyStore): profile list 15 -> profile -> assignments (offset 6) and key mappings
/// (offset 14); only the main layer exists. Buttons: 0 left, 1 right, 2 wheel click, 3 the button behind the wheel,
/// 4 the button underneath, 5-16 side keys 1-12.
/// </summary>
internal static class MouseStore
{
    /// <summary>Tag of the mouse's assignments file (the keyboard's is 45); the body has the same layout.</summary>
    public const ushort AssignTag = 0xAC3D;
    private const ushort RemapHeader = 1902;

    public static async Task<(List<MouseButton> Buttons, string ProfileName)> LoadAsync(MouseBragi m)
    {
        var list = await m.ReadFileAsync(15) ?? throw new BragiException("The mouse has no profile list.");
        if (list.Length < 6 || BinaryPrimitives.ReadUInt16LittleEndian(list.AsSpan(2)) == 0)
            throw new BragiException("The mouse has no profiles.");
        ushort profileId = BinaryPrimitives.ReadUInt16LittleEndian(list.AsSpan(4));
        var p = await m.ReadFileAsync(profileId) ?? throw new BragiException($"Mouse profile {profileId} is missing.");
        ushort U(int o) => o + 2 <= p.Length ? BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(o)) : (ushort)0;
        ushort assignFile = U(6), mapFile = U(14);
        int nameLen = U(30);
        string name = 32 + nameLen <= p.Length ? System.Text.Encoding.UTF8.GetString(p, 32, nameLen).TrimEnd('\0') : "";
        var profileFiles = new HashSet<ushort> { 15, profileId };
        for (int o = 6; o <= 28; o += 2) if (U(o) != 0) profileFiles.Add(U(o));

        var buttons = new List<MouseButton>();
        if (assignFile == 0 || mapFile == 0) return (buttons, name); // nothing remapped on this profile
        var map = await m.ReadFileAsync(mapFile) ?? [];
        var assign = await m.ReadFileAsync(assignFile) ?? [];
        if (assign.Length < 4) return (buttons, name);
        ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(assign);
        if (tag != AssignTag) throw new BragiException($"Unknown mouse assignment format ({tag}).");

        // key, count, count x (flags, file, options). The mouse has only the main layer (flags 0).
        int a = 4;
        while (a + 2 <= assign.Length)
        {
            byte key = assign[a];
            int n = assign[a + 1];
            a += 2;
            for (int j = 0; j < n && a + 6 <= assign.Length; j++, a += 6)
            {
                ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(assign.AsSpan(a));
                ushort file = BinaryPrimitives.ReadUInt16LittleEndian(assign.AsSpan(a + 2));
                ushort options = BinaryPrimitives.ReadUInt16LittleEndian(assign.AsSpan(a + 4));
                if (flags != 0 || profileFiles.Contains(file)) continue;
                // Key-mapping bit 0 set = the button still does its own default, so the assignment isn't active.
                if (key < map.Length - 2 && (map[2 + key] & 1) != 0) continue;
                var d = await m.ReadFileAsync(file);
                var action = d == null ? new KeyAction(ActionKind.Kept, [], $"Missing action file {file}") : Decode(d);
                if (action.Macro is { } macro) action = KeyAction.FromMacro(macro with { StopOnRelease = (options & 64) != 0 });
                buttons.Add(new MouseButton(key, action, file));
            }
        }
        return (buttons, name);
    }

    /// <summary>
    /// The keyboard's decoder, except that a mouse-button action is 9 bytes here (no trailing byte), which the keyboard
    /// decoder rejects as too short.
    /// </summary>
    public static KeyAction Decode(byte[] d)
    {
        if (d.Length == 9 && BinaryPrimitives.ReadUInt16LittleEndian(d) == RemapHeader && d[2] == 2)
            return KeyAction.Mouse(d[8]);
        return KeyStore.DecodeAction(d);
    }
}
