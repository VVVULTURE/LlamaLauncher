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
/// <param name="Tensors">Every weight tensor's name and size in the file, or null if the table couldn't be read.</param>
/// <remarks>
/// For looped models (layers <c>loop.start</c> to <c>loop.end</c> run <c>loop.count</c> times per
/// token, as in Inkling 2), each extra pass has its own KV cache slots, so those layers are
/// counted once per pass in the per-token figures.
/// </remarks>
public sealed record GgufInfo(
    string Architecture,
    int BlockCount,
    long KeyElementsPerToken,
    long ValueElementsPerToken,
    long SwaKeyElementsPerToken,
    long SwaValueElementsPerToken,
    int SlidingWindow,
    int ExpertCount,
    IReadOnlyList<GgufTensor>? Tensors = null)
{
    public bool IsMoe => ExpertCount > 1;
}

/// <summary>One weight tensor in a GGUF file and the bytes it occupies.</summary>
public sealed record GgufTensor(string Name, long Bytes);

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

            var tensorCount = br.ReadUInt64();
            var kvCount = br.ReadUInt64();  // metadata entries

            var scalars = new Dictionary<string, long>(StringComparer.Ordinal);
            var arrays = new Dictionary<string, long[]>(StringComparer.Ordinal);
            var architecture = string.Empty;
            long alignment = 32;            // GGUF default when general.alignment is absent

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
                    if (key == "general.alignment" && value > 0) alignment = value;
                    else if (IsInteresting(key)) scalars[key] = value;
                    continue;
                }

                SkipValue(br, type);
            }

            if (string.IsNullOrEmpty(architecture)) return null;
            var info = Build(architecture, scalars, arrays);
            if (info is null) return null;

            // The tensor table follows the metadata. It is optional for the estimate: a file
            // whose table can't be read still gets the header-based figures.
            var tensors = TryReadTensors(br, fs.Length, tensorCount, alignment);
            return tensors is null ? info : info with { Tensors = tensors };
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads each tensor's name and data offset and sizes it from the gap to the next
    /// tensor (the data section is contiguous), so no per-type size table is needed.
    /// </summary>
    private static IReadOnlyList<GgufTensor>? TryReadTensors(BinaryReader br, long fileLength, ulong count, long alignment)
    {
        try
        {
            if (count == 0 || count > 1_000_000) return null;

            var names = new string[count];
            var offsets = new long[count];
            for (ulong i = 0; i < count; i++)
            {
                names[i] = ReadString(br);
                var dims = br.ReadUInt32();
                if (dims > 8) return null;
                for (var d = 0; d < dims; d++) _ = br.ReadUInt64();
                _ = br.ReadUInt32();                       // ggml type
                offsets[i] = checked((long)br.ReadUInt64());
            }

            var infoEnd = br.BaseStream.Position;
            var dataStart = (infoEnd + alignment - 1) / alignment * alignment;
            var dataLength = fileLength - dataStart;
            if (dataLength <= 0) return null;

            var order = new int[count];
            for (var i = 0; i < order.Length; i++) order[i] = i;
            Array.Sort(order, (a, b) => offsets[a].CompareTo(offsets[b]));

            var result = new GgufTensor[count];
            for (var k = 0; k < order.Length; k++)
            {
                var idx = order[k];
                var next = k + 1 < order.Length ? offsets[order[k + 1]] : dataLength;
                var bytes = next - offsets[idx];
                if (bytes < 0 || offsets[idx] > dataLength) return null;
                result[idx] = new GgufTensor(names[idx], bytes);
            }
            return result;
        }
        catch (Exception ex) when (ex is IOException or OverflowException or ArgumentException or EndOfStreamException)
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

        // Missing embedding_length (or head_count) would give a head size of 0 and an estimate
        // of "no KV cache"; fall back to the common 128 instead.
        var headDim = heads > 0 && embedding > 0 ? embedding / heads : 128;
        if (headDim <= 0) headDim = 128;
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

        // Looped models: layers [loop.start, loop.end) run loop.count times per token, and
        // llama.cpp gives every extra pass its own cache slots (inkling2_loop).
        var loopStart = (int)Scalar("loop.start");
        var loopEnd = (int)Scalar("loop.end");
        var loopCount = (int)Scalar("loop.count");
        var hasLoop = loopCount > 1 && loopStart >= 0 && loopStart < loopEnd && loopEnd <= blocks;

        long fullK = 0, fullV = 0, swaK = 0, swaV = 0;
        for (var l = 0; l < blocks; l++)
        {
            var passes = hasLoop && l >= loopStart && l < loopEnd ? loopCount : 1;
            var k = kvHeads[l] * keyLength * passes;
            var v = kvHeads[l] * valueLength * passes;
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
            or "attention.value_length" or "attention.sliding_window" or "attention.sliding_window_pattern"
            or "loop.start" or "loop.end" or "loop.count";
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
