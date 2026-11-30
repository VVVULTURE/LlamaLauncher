using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace LlamaLauncher.Services;

/// <summary>
/// The parts of a GGUF header that the memory estimate needs: layer count, attention
/// shape, expert count and sliding-window layout. Read once per file and cached by
/// <see cref="GgufInfoReader"/>.
/// </summary>
/// <param name="Architecture">general.architecture, e.g. "qwen3" or "gemma3".</param>
/// <param name="BlockCount">Number of transformer layers.</param>
/// <param name="KeyElementsPerToken">K-cache elements one token needs, summed over the layers that keep a full KV cache.</param>
/// <param name="ValueElementsPerToken">V-cache elements one token needs, summed the same way.</param>
/// <param name="SwaKeyElementsPerToken">K-cache elements per token in sliding-window layers.</param>
/// <param name="SwaValueElementsPerToken">V-cache elements per token in sliding-window layers.</param>
/// <param name="SlidingWindow">Sliding-window size in tokens, or 0 when the model has none.</param>
/// <param name="ExpertCount">Number of experts for MoE models, otherwise 0.</param>
public sealed record GgufInfo(
    string Architecture,
    int BlockCount,
    long KeyElementsPerToken,
    long ValueElementsPerToken,
    long SwaKeyElementsPerToken,
    long SwaValueElementsPerToken,
    int SlidingWindow,
    int ExpertCount)
{
    public bool IsMoe => ExpertCount > 1;
}

/// <summary>Reads <see cref="GgufInfo"/> from a .gguf file's metadata, without touching the tensor data.</summary>
public static class GgufInfoReader
{
    private const uint GgufMagic = 0x46554747; // "GGUF" little-endian

    private static readonly Dictionary<string, (long Ticks, long Length, GgufInfo? Info)> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly object CacheLock = new();

    /// <summary>Returns the cached info for <paramref name="path"/>, reading it if the file changed. Null when unreadable.</summary>
    public static GgufInfo? Get(string path)
    {
        FileInfo file;
        try
        {
            file = new FileInfo(path);
            if (!file.Exists) return null;
        }
        catch (Exception)
        {
            return null;
        }

        var ticks = file.LastWriteTimeUtc.Ticks;
        lock (CacheLock)
        {
            if (Cache.TryGetValue(path, out var hit) && hit.Ticks == ticks && hit.Length == file.Length)
                return hit.Info;
        }

        var info = TryRead(path);
        lock (CacheLock)
        {
            Cache[path] = (ticks, file.Length, info);
        }
        return info;
    }

    /// <summary>True when the info for this file is already cached (so <see cref="Get"/> won't touch the disk).</summary>
    public static bool IsCached(string path)
    {
        lock (CacheLock)
        {
            return Cache.ContainsKey(path);
        }
    }

    private static GgufInfo? TryRead(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
            using var br = new BinaryReader(fs, Encoding.UTF8);

            if (br.ReadUInt32() != GgufMagic) return null;
            var version = br.ReadUInt32();
            if (version < 2) return null;

            _ = br.ReadUInt64();            // tensor count
            var kvCount = br.ReadUInt64();  // metadata entries

            var scalars = new Dictionary<string, long>(StringComparer.Ordinal);
            var arrays = new Dictionary<string, long[]>(StringComparer.Ordinal);
            var architecture = string.Empty;

            for (ulong i = 0; i < kvCount; i++)
            {
                var key = ReadString(br);
                var type = br.ReadUInt32();

                if (key == "general.architecture" && type == 8)
                {
                    architecture = ReadString(br);
                    continue;
                }

                if (type == 9)
                {
                    var elemType = br.ReadUInt32();
                    var count = br.ReadUInt64();
                    if (IsInteresting(key) && IsInteger(elemType) && count <= 4096)
                    {
                        var values = new long[count];
                        for (ulong j = 0; j < count; j++) values[j] = ReadInteger(br, elemType);
                        arrays[key] = values;
                    }
                    else
                    {
                        SkipArray(br, elemType, count);
                    }
                    continue;
                }

                if (IsInteger(type))
                {
                    var value = ReadInteger(br, type);
                    if (IsInteresting(key)) scalars[key] = value;
                    continue;
                }

                SkipValue(br, type);
            }

            if (string.IsNullOrEmpty(architecture)) return null;
            return Build(architecture, scalars, arrays);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static GgufInfo? Build(string arch, Dictionary<string, long> scalars, Dictionary<string, long[]> arrays)
    {
        long Scalar(string name, long fallback = 0)
            => scalars.TryGetValue(arch + "." + name, out var v) ? v : fallback;

        var blocks = (int)Scalar("block_count");
        if (blocks <= 0) return null;

        var embedding = Scalar("embedding_length");
        var heads = Scalar("attention.head_count");
        if (heads <= 0 && arrays.TryGetValue(arch + ".attention.head_count", out var headArr) && headArr.Length > 0)
            heads = headArr[0];

        var headDim = heads > 0 ? embedding / heads : 128;
        var keyLength = Scalar("attention.key_length", headDim);
        var valueLength = Scalar("attention.value_length", headDim);

        // KV heads per layer: a scalar, or an array (0 for layers without attention, as in some hybrids).
        var kvHeads = new long[blocks];
        if (arrays.TryGetValue(arch + ".attention.head_count_kv", out var kvArr) && kvArr.Length > 0)
        {
            for (var l = 0; l < blocks; l++) kvHeads[l] = kvArr[Math.Min(l, kvArr.Length - 1)];
        }
        else
        {
            var kv = Scalar("attention.head_count_kv", heads);
            for (var l = 0; l < blocks; l++) kvHeads[l] = kv;
        }

        // Hybrid models (recurrent + attention) that only attend every Nth layer.
        var fullInterval = (int)Scalar("full_attention_interval");
        if (fullInterval > 1)
        {
            for (var l = 0; l < blocks; l++)
                if ((l + 1) % fullInterval != 0) kvHeads[l] = 0;
        }

        // Sliding-window layers only keep `window` tokens of KV cache.
        var window = (int)Scalar("attention.sliding_window");
        var isSwa = new bool[blocks];
        if (window > 0)
        {
            if (arrays.TryGetValue(arch + ".attention.sliding_window_pattern", out var pattern) && pattern.Length > 0)
            {
                for (var l = 0; l < blocks; l++) isSwa[l] = pattern[Math.Min(l, pattern.Length - 1)] != 0;
            }
            else if (arch.StartsWith("gemma", StringComparison.OrdinalIgnoreCase))
            {
                // Gemma 2/3: every 6th layer is global, the rest are sliding-window.
                for (var l = 0; l < blocks; l++) isSwa[l] = (l + 1) % 6 != 0;
            }
        }

        long fullK = 0, fullV = 0, swaK = 0, swaV = 0;
        for (var l = 0; l < blocks; l++)
        {
            var k = kvHeads[l] * keyLength;
            var v = kvHeads[l] * valueLength;
            if (isSwa[l]) { swaK += k; swaV += v; }
            else { fullK += k; fullV += v; }
        }

        var experts = (int)Scalar("expert_count");
        return new GgufInfo(arch, blocks, fullK, fullV, swaK, swaV, window, experts);
    }

    private static bool IsInteresting(string key)
    {
        var dot = key.IndexOf('.');
        if (dot < 0 || key.StartsWith("general.", StringComparison.Ordinal)
            || key.StartsWith("tokenizer.", StringComparison.Ordinal))
            return false;

        var name = key[(dot + 1)..];
        return name is "block_count" or "embedding_length" or "expert_count" or "full_attention_interval"
            or "attention.head_count" or "attention.head_count_kv" or "attention.key_length"
            or "attention.value_length" or "attention.sliding_window" or "attention.sliding_window_pattern";
    }

    private static bool IsInteger(uint type) => type is 0 or 1 or 2 or 3 or 4 or 5 or 7 or 10 or 11;

    private static long ReadInteger(BinaryReader br, uint type) => type switch
    {
        0 => br.ReadByte(),
        1 => br.ReadSByte(),
        2 => br.ReadUInt16(),
        3 => br.ReadInt16(),
        4 => br.ReadUInt32(),
        5 => br.ReadInt32(),
        7 => br.ReadByte(),
        10 => (long)Math.Min(br.ReadUInt64(), long.MaxValue),
        11 => br.ReadInt64(),
        _ => throw new InvalidDataException($"Not an integer GGUF type {type}.")
    };

    private static string ReadString(BinaryReader br)
    {
        var len = br.ReadUInt64();
        var bytes = br.ReadBytes(checked((int)len));
        return Encoding.UTF8.GetString(bytes);
    }

    private static int FixedSize(uint type) => type switch
    {
        0 or 1 or 7 => 1,
        2 or 3 => 2,
        4 or 5 or 6 => 4,
        10 or 11 or 12 => 8,
        _ => 0
    };

    private static void SkipArray(BinaryReader br, uint elemType, ulong count)
    {
        var size = FixedSize(elemType);
        if (size > 0)
        {
            br.BaseStream.Seek(checked((long)count * size), SeekOrigin.Current);
            return;
        }

        for (ulong i = 0; i < count; i++) SkipValue(br, elemType);
    }

    private static void SkipValue(BinaryReader br, uint type)
    {
        var size = FixedSize(type);
        if (size > 0)
        {
            br.BaseStream.Seek(size, SeekOrigin.Current);
            return;
        }

        switch (type)
        {
            case 8:
                var len = br.ReadUInt64();
                br.BaseStream.Seek(checked((long)len), SeekOrigin.Current);
                break;
            case 9:
                var elemType = br.ReadUInt32();
                var count = br.ReadUInt64();
                SkipArray(br, elemType, count);
                break;
            default:
                throw new InvalidDataException($"Unknown GGUF value type {type}.");
        }
    }
}
