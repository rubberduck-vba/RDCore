using System.Buffers.Binary;
using System.Text;

namespace RDCore.Tests.Symbols;

/// <summary>
/// The bytes of the <c>.frx</c> of an invented UserForm: the VBE's 24-byte header, then a compound file ([MS-CFB]). The one made here holds one control,
/// in a form stream (<c>f</c>, [MS-OFORMS] 2.2.10) and an object stream (<c>o</c>) that holds the control's own data.
/// </summary>
internal static class UserFormCompanion
{
    private const int HeaderSize = 24, SectorSize = 512, EntrySize = 128;
    private const uint EndOfChain = 0xFFFFFFFE, Free = 0xFFFFFFFF, FatSector = 0xFFFFFFFD;

    // a class of the form's own table, and Microsoft Forms' CheckBox ([MS-OFORMS] 2.4.5).
    private const int FirstOfTheTable = 0x8000, ListBox = 24, CheckBox = 26;

    public static byte[] OfAnActiveXControl(string name, Guid classId, byte[] data) => Of(name, FirstOfTheTable, classId, data);

    // a MorphDataControl ([MS-OFORMS] 2.2.5) that stores its Picture (bit 28) alone, then the picture, then a TextProps that stores nothing.
    public static byte[] OfACheckBox(string name, byte[] picture) => Of(name, CheckBox, Guid.Empty,
    [
        0, 2, .. Int16(12), .. Int32(1 << 28), .. Int32(0), 0xFF, 0xFF, 0, 0,
        .. new Guid("0BE35204-8F91-11CE-9DE3-00AA004BB851").ToByteArray(), .. Int32(0x746C), .. Int32(picture.Length), .. picture,
        0, 2, .. Int16(4), .. Int32(0),
    ]);

    // a MorphDataControl that stores how many columns have a width (bit 15) alone, then a TextProps that stores nothing, then each width, in HIMETRIC
    // ([MS-OFORMS] 2.2.5.6).
    public static byte[] OfAListBox(string name, params int[] columnWidths) => Of(name, ListBox, Guid.Empty,
    [
        0, 2, .. Int16(12), .. Int32(1 << 15), .. Int32(0), .. Int16(columnWidths.Length), 0, 0,
        0, 2, .. Int16(4), .. Int32(0),
        .. columnWidths.SelectMany(width => (byte[])[0, 2, .. Int16(8), .. Int32(1), .. Int32(width)]),
    ]);

    // puts the header before a form's storage that a fixture has without it.
    public static byte[] OfStorage(byte[] storage)
    {
        byte[] file = [.. new byte[HeaderSize], .. storage];
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4), storage.Length);
        return file;
    }

    private static byte[] Of(string name, int classIndex, Guid classId, byte[] data)
    {
        // the sectors after the file's header: the FAT, the directory, then the two streams, of one sector each.
        var form = FormStream(name, classIndex, classId, data.Length);
        var file = new byte[HeaderSize + SectorSize * 5];
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4), SectorSize * 5);
        var storage = file.AsSpan(HeaderSize);
        WriteHeader(storage[..SectorSize]);
        uint[] chains = [FatSector, EndOfChain, EndOfChain, EndOfChain];
        for (var sector = 0; sector < SectorSize / 4; sector++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(storage[(SectorSize + sector * 4)..], sector < chains.Length ? chains[sector] : Free);
        }

        var directory = storage.Slice(SectorSize * 2, SectorSize);
        WriteEntry(directory, "Root Entry", type: 5, next: Free, child: 1, start: EndOfChain, size: 0);
        WriteEntry(directory[EntrySize..], "f", type: 2, next: 2, child: Free, start: 2, size: form.Length);
        WriteEntry(directory[(EntrySize * 2)..], "o", type: 2, next: Free, child: Free, start: 3, size: data.Length);
        form.CopyTo(storage[(SectorSize * 3)..]);
        data.CopyTo(storage[(SectorSize * 4)..]);
        return file;
    }

    // version 3, sectors of 512 bytes; a mini stream cutoff of 0, so that no stream is in a mini stream.
    private static void WriteHeader(Span<byte> header)
    {
        ReadOnlySpan<byte> signature = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];
        signature.CopyTo(header);
        BinaryPrimitives.WriteUInt16LittleEndian(header[24..], 0x3E);
        BinaryPrimitives.WriteUInt16LittleEndian(header[26..], 3);
        BinaryPrimitives.WriteUInt16LittleEndian(header[28..], 0xFFFE);
        BinaryPrimitives.WriteUInt16LittleEndian(header[30..], 9);
        BinaryPrimitives.WriteUInt16LittleEndian(header[32..], 6);
        BinaryPrimitives.WriteUInt32LittleEndian(header[44..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header[48..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header[60..], EndOfChain);
        BinaryPrimitives.WriteUInt32LittleEndian(header[68..], EndOfChain);
        for (var index = 0; index < 109; index++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(header[(76 + index * 4)..], index == 0 ? 0 : Free);
        }
    }

    private static void WriteEntry(Span<byte> entry, string name, byte type, uint next, uint child, uint start, int size)
    {
        var written = Encoding.Unicode.GetBytes(name + "\0");
        written.CopyTo(entry);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[64..], (ushort)written.Length);
        entry[66] = type;
        entry[67] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(entry[68..], Free);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[72..], next);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[76..], child);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[116..], start);
        BinaryPrimitives.WriteInt32LittleEndian(entry[120..], size);
    }

    // a FormControl that stores no property, a class table of the one class, and the site of the one control.
    private static byte[] FormStream(string name, int classIndex, Guid classId, int size)
    {
        var written = Encoding.Latin1.GetBytes(name);
        byte[] padded = [.. written, .. new byte[(4 - written.Length % 4) % 4]];

        // the site's Name (0), ID (2), ObjectStreamSize (5), TabIndex (6) and ClsidCacheIndex (7).
        const int Mask = 1 | 1 << 2 | 1 << 5 | 1 << 6 | 1 << 7;
        byte[] site = [.. Int32(Mask), .. Int32(written.Length | int.MinValue), .. Int32(1), .. Int32(size), .. Int16(0), .. Int16(classIndex), .. padded];
        return
        [
            0, 4, .. Int16(4), .. Int32(0),
            .. Int16(1), 0, 0, .. Int16(20), .. Int32(1), .. classId.ToByteArray(),
            .. Int32(1), .. Int32(4 + 4 + site.Length),
            0, 1, 0, 0,
            0, 0, .. Int16(site.Length), .. site,
        ];
    }

    private static byte[] Int16(int value) => BitConverter.GetBytes((ushort)value);

    private static byte[] Int32(int value) => BitConverter.GetBytes(value);
}
