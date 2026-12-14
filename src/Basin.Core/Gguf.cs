using System.Text;
using System.Text.Json;

namespace Basin;

// Reads the key/value header of a GGUF file (v2 and v3, little-endian). Array values such as
// the tokenizer vocabulary are skipped. Tensor data is never read.
public static class Gguf
{
    const uint Magic = 0x46554747;

    public static JsonElement ReadMetadata(string path)
    {
        using var stream = File.OpenRead(path);
        return ReadMetadata(stream);
    }

    public static JsonElement ReadMetadata(Stream stream)
    {
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        if (reader.ReadUInt32() != Magic) throw new InvalidDataException("Not a GGUF file.");
        uint version = reader.ReadUInt32();
        if (version is < 2 or > 3) throw new InvalidDataException($"Unsupported GGUF version {version}.");
        reader.ReadUInt64(); // tensor count
        ulong count = reader.ReadUInt64();
        if (count > 1_000_000) throw new InvalidDataException("Corrupt GGUF header.");
        var values = new Dictionary<string, object>();
        for (ulong i = 0; i < count; i++)
        {
            string key = ReadString(reader);
            object? value = ReadValue(reader, reader.ReadUInt32());
            if (value != null) values[key] = value;
        }
        return JsonSerializer.SerializeToElement(values);
    }

    static string ReadString(BinaryReader reader)
    {
        ulong length = reader.ReadUInt64();
        if (length > 64 * 1024 * 1024) throw new InvalidDataException("Corrupt GGUF string.");
        return Encoding.UTF8.GetString(reader.ReadBytes((int)length));
    }

    static object? ReadValue(BinaryReader reader, uint type) => type switch
    {
        0 => reader.ReadByte(),
        1 => reader.ReadSByte(),
        2 => reader.ReadUInt16(),
        3 => reader.ReadInt16(),
        4 => reader.ReadUInt32(),
        5 => reader.ReadInt32(),
        6 => reader.ReadSingle(),
        7 => reader.ReadBoolean(),
        8 => ReadString(reader),
        9 => SkipArray(reader),
        10 => reader.ReadUInt64(),
        11 => reader.ReadInt64(),
        12 => reader.ReadDouble(),
        _ => throw new InvalidDataException($"Unknown GGUF value type {type}.")
    };

    static object? SkipArray(BinaryReader reader)
    {
        uint type = reader.ReadUInt32();
        ulong length = reader.ReadUInt64();
        int size = type switch { 0 or 1 or 7 => 1, 2 or 3 => 2, 4 or 5 or 6 => 4, 10 or 11 or 12 => 8, _ => 0 };
        if (size > 0) reader.BaseStream.Seek((long)length * size, SeekOrigin.Current);
        else for (ulong i = 0; i < length; i++) ReadValue(reader, type);
        return null;
    }
}
