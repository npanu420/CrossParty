namespace PsApp.Core.Video;

/// <summary>Helpers for the NAL units of an H.264 Annex B stream and a minimal SPS parser (dimensions only).</summary>
public static class H264Sps
{
    public const int NalIdr = 5;
    public const int NalSps = 7;

    /// <summary>Lists the NAL units in an Annex B buffer (start code 00 00 01 / 00 00 00 01).</summary>
    public static List<(int Type, int Offset, int Length)> EnumerateNals(ReadOnlyMemory<byte> data)
    {
        var s = data.Span;
        var starts = new List<(int Payload, int Code)>();
        for (int i = 0; i + 3 <= s.Length; i++)
        {
            if (s[i] == 0 && s[i + 1] == 0 && s[i + 2] == 1)
            {
                starts.Add((i + 3, i));
                i += 2;
            }
        }
        var result = new List<(int, int, int)>(starts.Count);
        for (int k = 0; k < starts.Count; k++)
        {
            int payload = starts[k].Payload;
            int end = k + 1 < starts.Count ? starts[k + 1].Code : s.Length;
            // a 4-byte start code leaves a 00 at the end of the previous NAL
            while (end > payload && s[end - 1] == 0) end--;
            if (end > payload) result.Add((s[payload] & 0x1F, payload, end - payload));
        }
        return result;
    }

    /// <summary>
    /// Splits an Annex B stream into rough "access units" (SPS/PPS/IDR together, each slice on its own),
    /// useful for replaying a recorded dump.
    /// </summary>
    public static List<byte[]> SplitAccessUnits(byte[] data)
    {
        var nals = EnumerateNals(data);
        var units = new List<byte[]>();
        int start = 0;
        bool hasSlice = false;
        for (int i = 0; i <= nals.Count; i++)
        {
            bool boundary = i == nals.Count
                || (nals[i].Type == NalSps && i > start)
                || (nals[i].Type is 1 or NalIdr && hasSlice);
            if (boundary && i > start)
            {
                int from = Math.Max(nals[start].Offset - 3, 0);
                int to = i == nals.Count ? data.Length : nals[i].Offset - 3;
                units.Add(data[from..to]);
                start = i;
                hasSlice = false;
            }
            if (i < nals.Count && nals[i].Type is 1 or NalIdr) hasSlice = true;
        }
        return units;
    }

    /// <summary>Finds an SPS in the buffer and returns the frame dimensions (with cropping applied).</summary>
    public static bool TryGetDimensions(ReadOnlyMemory<byte> annexB, out int width, out int height)
    {
        foreach (var (type, offset, length) in EnumerateNals(annexB))
        {
            if (type != NalSps) continue;
            if (TryParseSps(annexB.Span.Slice(offset, length), out width, out height)) return true;
        }
        width = height = 0;
        return false;
    }

    /// <summary>True if the buffer contains an IDR (or an SPS, which always precedes an IDR): a safe point to start decoding.</summary>
    public static bool ContainsKeyframe(ReadOnlyMemory<byte> annexB)
    {
        foreach (var (type, _, _) in EnumerateNals(annexB))
            if (type is NalIdr or NalSps) return true;
        return false;
    }

    /// <summary>SPS parser; <paramref name="nal"/> includes the 1-byte NAL header.</summary>
    public static bool TryParseSps(ReadOnlySpan<byte> nal, out int width, out int height)
    {
        width = height = 0;
        try
        {
            var rbsp = RemoveEmulationPrevention(nal[1..]);
            var r = new BitReader(rbsp);
            int profileIdc = (int)r.Bits(8);
            r.Bits(8); // constraint flags + reserved
            r.Bits(8); // level_idc
            r.UE();    // seq_parameter_set_id

            int chromaFormat = 1;
            if (profileIdc is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
            {
                chromaFormat = (int)r.UE();
                if (chromaFormat == 3) r.Bits(1); // separate_colour_plane_flag
                r.UE(); r.UE();                   // bit depth luma/chroma - 8
                r.Bits(1);                        // qpprime_y_zero_transform_bypass_flag
                if (r.Bits(1) == 1)               // seq_scaling_matrix_present_flag
                {
                    int lists = chromaFormat != 3 ? 8 : 12;
                    for (int i = 0; i < lists; i++)
                        if (r.Bits(1) == 1) SkipScalingList(ref r, i < 6 ? 16 : 64);
                }
            }

            r.UE(); // log2_max_frame_num_minus4
            uint pocType = r.UE();
            if (pocType == 0) r.UE();
            else if (pocType == 1)
            {
                r.Bits(1); r.SE(); r.SE();
                uint n = r.UE();
                for (uint i = 0; i < n; i++) r.SE();
            }
            r.UE();  // max_num_ref_frames
            r.Bits(1); // gaps_in_frame_num_value_allowed_flag
            uint widthMbs = r.UE() + 1;
            uint heightMapUnits = r.UE() + 1;
            uint frameMbsOnly = r.Bits(1);
            if (frameMbsOnly == 0) r.Bits(1); // mb_adaptive_frame_field_flag
            r.Bits(1); // direct_8x8_inference_flag

            uint cropL = 0, cropR = 0, cropT = 0, cropB = 0;
            if (r.Bits(1) == 1)
            {
                cropL = r.UE(); cropR = r.UE(); cropT = r.UE(); cropB = r.UE();
            }

            int cropUnitX = 1, cropUnitY = 2 - (int)frameMbsOnly;
            if (chromaFormat != 0)
            {
                int subW = chromaFormat is 1 or 2 ? 2 : 1;
                int subH = chromaFormat == 1 ? 2 : 1;
                cropUnitX = subW;
                cropUnitY = subH * (2 - (int)frameMbsOnly);
            }

            width = (int)widthMbs * 16 - (int)(cropL + cropR) * cropUnitX;
            height = (int)(2 - frameMbsOnly) * (int)heightMapUnits * 16 - (int)(cropT + cropB) * cropUnitY;
            return width > 0 && height > 0;
        }
        catch (IndexOutOfRangeException) { return false; }
        catch (ArgumentOutOfRangeException) { return false; }
    }

    private static void SkipScalingList(ref BitReader r, int size)
    {
        int last = 8, next = 8;
        for (int j = 0; j < size; j++)
        {
            if (next != 0)
            {
                next = (last + r.SE() + 256) % 256;
            }
            last = next == 0 ? last : next;
        }
    }

    private static byte[] RemoveEmulationPrevention(ReadOnlySpan<byte> data)
    {
        var o = new List<byte>(data.Length);
        for (int i = 0; i < data.Length; i++)
        {
            if (i >= 2 && data[i] == 3 && data[i - 1] == 0 && data[i - 2] == 0) continue;
            o.Add(data[i]);
        }
        return o.ToArray();
    }

    private ref struct BitReader
    {
        private readonly byte[] _d;
        private int _pos;

        public BitReader(byte[] d) { _d = d; _pos = 0; }

        public uint Bits(int n)
        {
            uint v = 0;
            for (int i = 0; i < n; i++)
            {
                int byteIdx = _pos >> 3;
                if (byteIdx >= _d.Length) throw new IndexOutOfRangeException();
                v = (v << 1) | (uint)((_d[byteIdx] >> (7 - (_pos & 7))) & 1);
                _pos++;
            }
            return v;
        }

        public uint UE()
        {
            int zeros = 0;
            while (Bits(1) == 0)
            {
                if (++zeros > 31) throw new IndexOutOfRangeException();
            }
            return zeros == 0 ? 0 : (1u << zeros) - 1 + Bits(zeros);
        }

        public int SE()
        {
            uint k = UE();
            return (k & 1) == 1 ? (int)((k + 1) / 2) : -(int)(k / 2);
        }
    }
}
