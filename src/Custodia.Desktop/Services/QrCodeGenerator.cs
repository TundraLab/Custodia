using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace TundraDrive.Desktop.Services;

public static class QrCodeGenerator
{
    private sealed record VersionSpec(
        int Version,
        int TotalDataCodewords,
        int EcCodewordsPerBlock,
        int Group1Blocks,
        int Group1DataCodewords,
        int Group2Blocks,
        int Group2DataCodewords);

    // ISO/IEC 18004 capacity and block structure for Error Correction Level M (Versions 1..20).
    private static readonly VersionSpec[] EccMVersions =
    [
        new(1, 16, 10, 1, 16, 0, 0),
        new(2, 28, 16, 1, 28, 0, 0),
        new(3, 44, 26, 1, 44, 0, 0),
        new(4, 64, 18, 2, 32, 0, 0),
        new(5, 86, 24, 2, 43, 0, 0),
        new(6, 108, 16, 4, 27, 0, 0),
        new(7, 124, 18, 4, 31, 0, 0),
        new(8, 154, 22, 2, 38, 2, 39),
        new(9, 182, 22, 3, 36, 2, 37),
        new(10, 216, 26, 4, 43, 1, 44),
        new(11, 254, 30, 1, 50, 4, 51),
        new(12, 290, 22, 6, 36, 2, 37),
        new(13, 334, 22, 8, 37, 1, 38),
        new(14, 365, 24, 4, 40, 5, 41),
        new(15, 415, 24, 5, 41, 5, 42),
        new(16, 453, 28, 7, 45, 3, 46),
        new(17, 507, 28, 10, 46, 1, 47),
        new(18, 563, 26, 9, 43, 4, 44),
        new(19, 627, 26, 3, 44, 11, 45),
        new(20, 669, 26, 3, 41, 13, 42)
    ];

    private static readonly int[][] AlignmentPositions =
    [
        [],
        [6, 18],
        [6, 22],
        [6, 26],
        [6, 30],
        [6, 34],
        [6, 22, 38],
        [6, 24, 42],
        [6, 26, 46],
        [6, 28, 50],
        [6, 30, 54],
        [6, 32, 58],
        [6, 34, 62],
        [6, 26, 46, 66],
        [6, 26, 48, 70],
        [6, 26, 50, 74],
        [6, 30, 54, 78],
        [6, 30, 56, 82],
        [6, 30, 58, 86],
        [6, 34, 62, 90]
    ];

    public static bool[,] EncodeText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var payload = Encoding.UTF8.GetBytes(text);
        var spec = SelectVersionForBytePayload(payload.Length);
        var dataCodewords = BuildDataCodewords(payload, spec);
        var finalStream = BuildInterleavedCodewords(dataCodewords, spec);

        var size = spec.Version * 4 + 17;
        var modules = new bool[size, size];
        var isFunction = new bool[size, size];

        DrawFunctionPatterns(modules, isFunction, spec.Version);
        DrawCodewords(modules, isFunction, finalStream);

        var bestMask = 0;
        var bestPenalty = int.MaxValue;
        for (var mask = 0; mask < 8; mask++)
        {
            ApplyMask(modules, isFunction, mask);
            DrawFormatBits(modules, mask);
            var penalty = ComputePenaltyScore(modules);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestMask = mask;
            }
            ApplyMask(modules, isFunction, mask);
        }

        ApplyMask(modules, isFunction, bestMask);
        DrawFormatBits(modules, bestMask);
        return modules;
    }

    public static WriteableBitmap RenderBitmap(string text, int minPixelSize = 260)
    {
        var matrix = EncodeText(text);
        return RenderMatrixToBitmap(matrix, minPixelSize);
    }

    public static WriteableBitmap RenderMatrixToBitmap(bool[,] matrix, int minPixelSize = 260)
    {
        var (pixelSize, buffer) = RenderCircularBgraPixels(matrix, minPixelSize);

        var bitmap = new WriteableBitmap(
            new PixelSize(pixelSize, pixelSize),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Premul);

        using var locked = bitmap.Lock();
        var stride = locked.RowBytes;
        if (stride == pixelSize * 4)
        {
            Marshal.Copy(buffer, 0, locked.Address, buffer.Length);
        }
        else
        {
            var rowBytes = pixelSize * 4;
            for (var y = 0; y < pixelSize; y++)
            {
                Marshal.Copy(buffer, y * rowBytes, locked.Address + y * stride, rowBytes);
            }
        }

        return bitmap;
    }

    internal static (int PixelSize, byte[] BgraPixels) RenderCircularBgraPixels(bool[,] matrix, int minPixelSize = 260)
    {
        var moduleCount = matrix.GetLength(0);
        const double quietZone = 3.5;
        var halfExtent = moduleCount * 0.5 + quietZone;
        var circleRadiusModules = halfExtent * Math.Sqrt(2.0) + 1.25;
        var totalDiameterModules = circleRadiusModules * 2.0;

        var pixelSize = Math.Max(minPixelSize, (int)Math.Ceiling(totalDiameterModules * 4.0));
        var modulePx = pixelSize / totalDiameterModules;
        var centerPx = (pixelSize - 1) * 0.5;
        var circleRadiusPx = circleRadiusModules * modulePx - 1.0;
        var ringInnerPx = circleRadiusPx - Math.Max(2.5, modulePx * 1.15);

        var stride = pixelSize * 4;
        var buffer = new byte[stride * pixelSize];

        // Material 3 dark navy & cobalt ink on soft-white circular disc with Custodia blue outer halo.
        const byte bgB = 0xFF;
        const byte bgG = 0xF8;
        const byte bgR = 0xF4;
        const byte inkB = 0x36;
        const byte inkG = 0x1B;
        const byte inkR = 0x0D;
        const byte accentB = 0xA0;
        const byte accentG = 0x42;
        const byte accentR = 0x08;
        const byte haloB = 0xFA;
        const byte haloG = 0xC7;
        const byte haloR = 0xA8;

        var matrixHalf = moduleCount * 0.5;
        var hasCenterEmblem = moduleCount >= 29;
        var emblemRadiusMod = hasCenterEmblem ? 2.65 : 0.0;
        var outerRingMid = (circleRadiusPx + ringInnerPx) * 0.5;

        for (var y = 0; y < pixelSize; y++)
        {
            var dy = y - centerPx;
            var rowOffset = y * stride;
            var my = matrixHalf + dy / modulePx;

            for (var x = 0; x < pixelSize; x++)
            {
                var dx = x - centerPx;
                var distPx = Math.Sqrt(dx * dx + dy * dy);
                if (distPx > circleRadiusPx + 0.75)
                {
                    continue;
                }

                // Compute smooth outer circular edge alpha.
                var outerCoverage = Math.Clamp(circleRadiusPx + 0.5 - distPx, 0.0, 1.0);
                var pxOffset = rowOffset + x * 4;

                double b = bgB;
                double g = bgG;
                double r = bgR;

                // Dual M3 blue circular frame ring (light primary outer edge, cobalt inner band).
                var ringCoverage = distPx >= ringInnerPx - 0.5
                    ? Math.Clamp(distPx - (ringInnerPx - 0.5), 0.0, 1.0)
                    : 0.0;

                if (ringCoverage > 0.0)
                {
                    var useLightBand = distPx >= outerRingMid;
                    var bandB = useLightBand ? haloB : accentB;
                    var bandG = useLightBand ? haloG : accentG;
                    var bandR = useLightBand ? haloR : accentR;
                    b = bgB + (bandB - bgB) * ringCoverage;
                    g = bgG + (bandG - bgG) * ringCoverage;
                    r = bgR + (bandR - bgR) * ringCoverage;
                }
                else
                {
                    var mx = matrixHalf + dx / modulePx;
                    var distCenterMod = Math.Sqrt((mx - matrixHalf) * (mx - matrixHalf) + (my - matrixHalf) * (my - matrixHalf));

                    if (hasCenterEmblem && distCenterMod <= emblemRadiusMod + 0.55)
                    {
                        var relX = mx - matrixHalf;
                        var relY = my - matrixHalf;
                        SampleCenterEmblemPixel(relX, relY, distCenterMod, emblemRadiusMod, modulePx, out b, out g, out r);
                    }
                    else
                    {
                        var finderCoverage = SampleCircularFinderCoverage(mx, my, moduleCount, modulePx, out var useAccentEye);
                        if (finderCoverage >= 0.0)
                        {
                            var fgB = useAccentEye ? accentB : inkB;
                            var fgG = useAccentEye ? accentG : inkG;
                            var fgR = useAccentEye ? accentR : inkR;
                            b = bgB + (fgB - bgB) * finderCoverage;
                            g = bgG + (fgG - bgG) * finderCoverage;
                            r = bgR + (fgR - bgR) * finderCoverage;
                        }
                        else
                        {
                            var col = (int)Math.Floor(mx);
                            var row = (int)Math.Floor(my);
                            var isInMatrix = col >= 0 && col < moduleCount && row >= 0 && row < moduleCount;

                            if (isInMatrix && matrix[row, col])
                            {
                                var mdx = mx - (col + 0.5);
                                var mdy = my - (row + 0.5);
                                var distModPx = Math.Sqrt(mdx * mdx + mdy * mdy) * modulePx;
                                var dotRadiusPx = modulePx * 0.44;
                                var dotCoverage = Math.Clamp(dotRadiusPx + 0.5 - distModPx, 0.0, 1.0);
                                if (dotCoverage > 0.0)
                                {
                                    b = bgB + (inkB - bgB) * dotCoverage;
                                    g = bgG + (inkG - bgG) * dotCoverage;
                                    r = bgR + (inkR - bgR) * dotCoverage;
                                }
                            }
                            else if (!isInMatrix && distPx < ringInnerPx - modulePx * 1.1)
                            {
                                // Decorative subtle radar dots strictly outside the 2.2-module quiet zone.
                                var outsideQuiet = mx < -2.2 || mx > moduleCount + 2.2 || my < -2.2 || my > moduleCount + 2.2;
                                if (outsideQuiet && IsDecorativeOrbitDot(col, row, matrixHalf, moduleCount))
                                {
                                    var mdx = mx - (col + 0.5);
                                    var mdy = my - (row + 0.5);
                                    var distModPx = Math.Sqrt(mdx * mdx + mdy * mdy) * modulePx;
                                    var dotRadiusPx = modulePx * 0.30;
                                    var dotCoverage = Math.Clamp(dotRadiusPx + 0.5 - distModPx, 0.0, 1.0);
                                    if (dotCoverage > 0.0)
                                    {
                                        b = bgB + (haloB - bgB) * dotCoverage * 0.65;
                                        g = bgG + (haloG - bgG) * dotCoverage * 0.65;
                                        r = bgR + (haloR - bgR) * dotCoverage * 0.65;
                                    }
                                }
                            }
                        }
                    }
                }

                var a = (byte)Math.Round(outerCoverage * 255.0);
                buffer[pxOffset] = (byte)Math.Round(b * outerCoverage);
                buffer[pxOffset + 1] = (byte)Math.Round(g * outerCoverage);
                buffer[pxOffset + 2] = (byte)Math.Round(r * outerCoverage);
                buffer[pxOffset + 3] = a;
            }
        }

        return (pixelSize, buffer);
    }

    private static bool IsDecorativeOrbitDot(int col, int row, double half, int moduleCount)
    {
        var hash = unchecked((uint)(col * 73856093 ^ row * 19349663 ^ moduleCount));
        return (hash % 3) == 0;
    }

    private static void SampleCenterEmblemPixel(
        double relX,
        double relY,
        double distMod,
        double emblemRadiusMod,
        double modulePx,
        out double b,
        out double g,
        out double r)
    {
        // Clean light halo margin around the circular Custodia emblem.
        const double bgB = 0xFF;
        const double bgG = 0xF8;
        const double bgR = 0xF4;
        const double navyB = 0xA0;
        const double navyG = 0x42;
        const double navyR = 0x08;
        const double cyanB = 0xFA;
        const double cyanG = 0xC7;
        const double cyanR = 0xA8;

        var aa = 0.5 / Math.Max(1.0, modulePx);
        var badgeR = emblemRadiusMod - 0.55;
        if (distMod > badgeR + aa)
        {
            b = bgB;
            g = bgG;
            r = bgR;
            return;
        }

        var badgeCov = Math.Clamp((badgeR + aa - distMod) / (2.0 * aa), 0.0, 1.0);

        // Minimalist Custodia stylized 'C' ring inside the cobalt circle.
        var ringOuter = badgeR * 0.66;
        var ringInner = badgeR * 0.34;
        var openGap = relX > 0.15 && Math.Abs(relY) < relX * 0.65;
        var onGlyph = !openGap && distMod >= ringInner && distMod <= ringOuter;

        var fgB = onGlyph ? cyanB : navyB;
        var fgG = onGlyph ? cyanG : navyG;
        var fgR = onGlyph ? cyanR : navyR;

        b = bgB + (fgB - bgB) * badgeCov;
        g = bgG + (fgG - bgG) * badgeCov;
        r = bgR + (fgR - bgR) * badgeCov;
    }

    private static double SampleCircularFinderCoverage(
        double mx,
        double my,
        int moduleCount,
        double modulePx,
        out bool useAccentCore)
    {
        useAccentCore = false;

        double eyeCenterX;
        double eyeCenterY;
        if (mx >= -0.5 && mx <= 7.5 && my >= -0.5 && my <= 7.5)
        {
            eyeCenterX = 3.5;
            eyeCenterY = 3.5;
        }
        else if (mx >= moduleCount - 7.5 && mx <= moduleCount + 0.5 && my >= -0.5 && my <= 7.5)
        {
            eyeCenterX = moduleCount - 3.5;
            eyeCenterY = 3.5;
        }
        else if (mx >= -0.5 && mx <= 7.5 && my >= moduleCount - 7.5 && my <= moduleCount + 0.5)
        {
            eyeCenterX = 3.5;
            eyeCenterY = moduleCount - 3.5;
        }
        else
        {
            return -1.0;
        }

        var dMod = Math.Sqrt((mx - eyeCenterX) * (mx - eyeCenterX) + (my - eyeCenterY) * (my - eyeCenterY));
        var aa = 0.55 / Math.Max(1.0, modulePx);

        // Maintain strict 1:1:3:1:1 finder ring proportions across 360 degrees.
        var ringOuter = 3.48;
        var ringInner = 2.48;
        var coreRadius = 1.52;

        if (dMod <= coreRadius + aa)
        {
            useAccentCore = true;
            return Math.Clamp((coreRadius + aa - dMod) / (2.0 * aa), 0.0, 1.0);
        }

        if (dMod >= ringInner - aa && dMod <= ringOuter + aa)
        {
            var inEdge = Math.Clamp((dMod - (ringInner - aa)) / (2.0 * aa), 0.0, 1.0);
            var outEdge = Math.Clamp((ringOuter + aa - dMod) / (2.0 * aa), 0.0, 1.0);
            return Math.Min(inEdge, outEdge);
        }

        return 0.0;
    }

    private static VersionSpec SelectVersionForBytePayload(int byteCount)
    {
        foreach (var spec in EccMVersions)
        {
            var countBits = spec.Version <= 9 ? 8 : 16;
            var requiredBits = 4 + countBits + byteCount * 8;
            if (requiredBits <= spec.TotalDataCodewords * 8)
            {
                return spec;
            }
        }

        throw new ArgumentException($"Payload too long for QR Code ({byteCount} bytes).", nameof(byteCount));
    }

    private static byte[] BuildDataCodewords(byte[] payload, VersionSpec spec)
    {
        var totalDataBits = spec.TotalDataCodewords * 8;
        var bits = new List<bool>(totalDataBits);

        AppendBits(bits, 0b0100, 4);
        AppendBits(bits, payload.Length, spec.Version <= 9 ? 8 : 16);
        foreach (var b in payload)
        {
            AppendBits(bits, b, 8);
        }

        var terminatorBits = Math.Min(4, totalDataBits - bits.Count);
        for (var i = 0; i < terminatorBits; i++)
        {
            bits.Add(false);
        }

        while (bits.Count % 8 != 0)
        {
            bits.Add(false);
        }

        var codewords = new byte[spec.TotalDataCodewords];
        var byteIndex = 0;
        for (var i = 0; i < bits.Count; i += 8)
        {
            byte val = 0;
            for (var bit = 0; bit < 8; bit++)
            {
                val = (byte)((val << 1) | (bits[i + bit] ? 1 : 0));
            }
            codewords[byteIndex++] = val;
        }

        var padToggle = true;
        while (byteIndex < codewords.Length)
        {
            codewords[byteIndex++] = padToggle ? (byte)0xEC : (byte)0x11;
            padToggle = !padToggle;
        }

        return codewords;
    }

    private static byte[] BuildInterleavedCodewords(byte[] dataCodewords, VersionSpec spec)
    {
        var totalBlocks = spec.Group1Blocks + spec.Group2Blocks;
        var dataBlocks = new byte[totalBlocks][];
        var ecBlocks = new byte[totalBlocks][];
        var rsDivisor = ComputeReedSolomonDivisor(spec.EcCodewordsPerBlock);

        var offset = 0;
        var blockIdx = 0;
        for (var i = 0; i < spec.Group1Blocks; i++, blockIdx++)
        {
            var len = spec.Group1DataCodewords;
            dataBlocks[blockIdx] = dataCodewords.AsSpan(offset, len).ToArray();
            ecBlocks[blockIdx] = ComputeReedSolomonRemainder(dataBlocks[blockIdx], rsDivisor);
            offset += len;
        }

        for (var i = 0; i < spec.Group2Blocks; i++, blockIdx++)
        {
            var len = spec.Group2DataCodewords;
            dataBlocks[blockIdx] = dataCodewords.AsSpan(offset, len).ToArray();
            ecBlocks[blockIdx] = ComputeReedSolomonRemainder(dataBlocks[blockIdx], rsDivisor);
            offset += len;
        }

        var totalLen = dataCodewords.Length + totalBlocks * spec.EcCodewordsPerBlock;
        var result = new byte[totalLen];
        var outIdx = 0;
        var maxDataLen = Math.Max(spec.Group1DataCodewords, spec.Group2DataCodewords);

        for (var col = 0; col < maxDataLen; col++)
        {
            for (var b = 0; b < totalBlocks; b++)
            {
                if (col < dataBlocks[b].Length)
                {
                    result[outIdx++] = dataBlocks[b][col];
                }
            }
        }

        for (var col = 0; col < spec.EcCodewordsPerBlock; col++)
        {
            for (var b = 0; b < totalBlocks; b++)
            {
                result[outIdx++] = ecBlocks[b][col];
            }
        }

        return result;
    }

    private static byte[] ComputeReedSolomonDivisor(int degree)
    {
        var result = new byte[degree];
        result[degree - 1] = 1;

        var root = 1;
        for (var i = 0; i < degree; i++)
        {
            for (var j = 0; j < degree; j++)
            {
                result[j] = MultiplyGf256(result[j], (byte)root);
                if (j + 1 < degree)
                {
                    result[j] ^= result[j + 1];
                }
            }
            root = MultiplyGf256((byte)root, 0x02);
        }

        return result;
    }

    private static byte[] ComputeReedSolomonRemainder(byte[] data, byte[] divisor)
    {
        var ecLen = divisor.Length;
        var result = new byte[ecLen];
        foreach (var b in data)
        {
            var factor = (byte)(b ^ result[0]);
            Buffer.BlockCopy(result, 1, result, 0, ecLen - 1);
            result[ecLen - 1] = 0;
            for (var i = 0; i < ecLen; i++)
            {
                result[i] ^= MultiplyGf256(divisor[i], factor);
            }
        }

        return result;
    }

    private static byte MultiplyGf256(byte a, byte b)
    {
        var res = 0;
        for (var i = 7; i >= 0; i--)
        {
            res = (res << 1) ^ ((res >> 7) * 0x11D);
            res ^= ((b >> i) & 1) * a;
        }
        return (byte)res;
    }

    private static void DrawFunctionPatterns(bool[,] modules, bool[,] isFunction, int version)
    {
        var size = modules.GetLength(0);

        for (var i = 0; i < size; i++)
        {
            SetFunctionModule(modules, isFunction, 6, i, i % 2 == 0);
            SetFunctionModule(modules, isFunction, i, 6, i % 2 == 0);
        }

        DrawFinderPattern(modules, isFunction, 3, 3);
        DrawFinderPattern(modules, isFunction, 3, size - 4);
        DrawFinderPattern(modules, isFunction, size - 4, 3);

        var align = AlignmentPositions[version - 1];
        for (var i = 0; i < align.Length; i++)
        {
            for (var j = 0; j < align.Length; j++)
            {
                var isCorner = (i == 0 && j == 0) ||
                               (i == 0 && j == align.Length - 1) ||
                               (i == align.Length - 1 && j == 0);
                if (!isCorner)
                {
                    DrawAlignmentPattern(modules, isFunction, align[i], align[j]);
                }
            }
        }

        // Reserve format bits (populated during mask evaluation) and fixed dark module.
        for (var i = 0; i <= 8; i++)
        {
            if (i != 6)
            {
                SetFunctionModule(modules, isFunction, 8, i, false);
                SetFunctionModule(modules, isFunction, i, 8, false);
            }
        }

        for (var i = 0; i < 8; i++)
        {
            SetFunctionModule(modules, isFunction, 8, size - 1 - i, false);
            if (i < 7)
            {
                SetFunctionModule(modules, isFunction, size - 1 - i, 8, false);
            }
        }

        SetFunctionModule(modules, isFunction, size - 8, 8, true);

        if (version >= 7)
        {
            DrawVersionBits(modules, isFunction, version);
        }
    }

    private static void DrawFinderPattern(bool[,] modules, bool[,] isFunction, int centerY, int centerX)
    {
        var size = modules.GetLength(0);
        for (var dy = -4; dy <= 4; dy++)
        {
            for (var dx = -4; dx <= 4; dx++)
            {
                var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                var y = centerY + dy;
                var x = centerX + dx;
                if (x >= 0 && x < size && y >= 0 && y < size)
                {
                    SetFunctionModule(modules, isFunction, y, x, dist != 2 && dist != 4);
                }
            }
        }
    }

    private static void DrawAlignmentPattern(bool[,] modules, bool[,] isFunction, int centerY, int centerX)
    {
        for (var dy = -2; dy <= 2; dy++)
        {
            for (var dx = -2; dx <= 2; dx++)
            {
                var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                SetFunctionModule(modules, isFunction, centerY + dy, centerX + dx, dist != 1);
            }
        }
    }

    private static void DrawVersionBits(bool[,] modules, bool[,] isFunction, int version)
    {
        var size = modules.GetLength(0);
        var rem = version;
        for (var i = 0; i < 12; i++)
        {
            rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
        }

        var bits = (version << 12) | rem;
        for (var i = 0; i < 18; i++)
        {
            var bit = ((bits >> i) & 1) != 0;
            var a = size - 11 + i % 3;
            var b = i / 3;
            SetFunctionModule(modules, isFunction, a, b, bit);
            SetFunctionModule(modules, isFunction, b, a, bit);
        }
    }

    private static void DrawFormatBits(bool[,] modules, int mask)
    {
        var size = modules.GetLength(0);
        // ECC Level M indicator = 0b00.
        var data = mask;
        var rem = data;
        for (var i = 0; i < 10; i++)
        {
            rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        }

        var bits = ((data << 10) | rem) ^ 0x5412;

        // Copy 1 (around top-left finder): MSB bit 14 at (8,0) down to LSB bit 0 at (0,8).
        for (var i = 0; i <= 5; i++)
        {
            modules[8, i] = ((bits >> (14 - i)) & 1) != 0;
        }
        modules[8, 7] = ((bits >> 8) & 1) != 0;
        modules[8, 8] = ((bits >> 7) & 1) != 0;
        modules[7, 8] = ((bits >> 6) & 1) != 0;
        for (var i = 0; i <= 5; i++)
        {
            modules[5 - i, 8] = ((bits >> (5 - i)) & 1) != 0;
        }

        // Copy 2 (bottom-left and top-right finders): MSB bit 14 at (size-1,8) to LSB bit 0 at (8,size-1).
        for (var i = 0; i <= 6; i++)
        {
            modules[size - 1 - i, 8] = ((bits >> (14 - i)) & 1) != 0;
        }
        for (var i = 0; i <= 7; i++)
        {
            modules[8, size - 8 + i] = ((bits >> (7 - i)) & 1) != 0;
        }
        modules[size - 8, 8] = true;
    }

    private static void DrawCodewords(bool[,] modules, bool[,] isFunction, byte[] data)
    {
        var size = modules.GetLength(0);
        var bitIndex = 0;

        for (var right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6)
            {
                right = 5;
            }

            for (var vert = 0; vert < size; vert++)
            {
                for (var j = 0; j < 2; j++)
                {
                    var x = right - j;
                    var upward = ((right + 1) & 2) == 0;
                    var y = upward ? size - 1 - vert : vert;
                    if (!isFunction[y, x] && bitIndex < data.Length * 8)
                    {
                        modules[y, x] = ((data[bitIndex >> 3] >> (7 - (bitIndex & 7))) & 1) != 0;
                        bitIndex++;
                    }
                }
            }
        }
    }

    private static void ApplyMask(bool[,] modules, bool[,] isFunction, int mask)
    {
        var size = modules.GetLength(0);
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                if (isFunction[y, x])
                {
                    continue;
                }

                var invert = mask switch
                {
                    0 => (x + y) % 2 == 0,
                    1 => y % 2 == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => (x / 3 + y / 2) % 2 == 0,
                    5 => x * y % 2 + x * y % 3 == 0,
                    6 => (x * y % 2 + x * y % 3) % 2 == 0,
                    7 => ((x + y) % 2 + x * y % 3) % 2 == 0,
                    _ => false
                };

                if (invert)
                {
                    modules[y, x] = !modules[y, x];
                }
            }
        }
    }

    private static int ComputePenaltyScore(bool[,] modules)
    {
        var size = modules.GetLength(0);
        var penalty = 0;

        for (var y = 0; y < size; y++)
        {
            var runColorX = false;
            var runLenX = 0;
            var runColorY = false;
            var runLenY = 0;
            for (var x = 0; x < size; x++)
            {
                var cx = modules[y, x];
                if (x > 0 && cx == runColorX)
                {
                    runLenX++;
                    if (runLenX == 5)
                    {
                        penalty += 3;
                    }
                    else if (runLenX > 5)
                    {
                        penalty++;
                    }
                }
                else
                {
                    runColorX = cx;
                    runLenX = 1;
                }

                var cy = modules[x, y];
                if (x > 0 && cy == runColorY)
                {
                    runLenY++;
                    if (runLenY == 5)
                    {
                        penalty += 3;
                    }
                    else if (runLenY > 5)
                    {
                        penalty++;
                    }
                }
                else
                {
                    runColorY = cy;
                    runLenY = 1;
                }
            }
        }

        for (var y = 0; y < size - 1; y++)
        {
            for (var x = 0; x < size - 1; x++)
            {
                var color = modules[y, x];
                if (color == modules[y, x + 1] &&
                    color == modules[y + 1, x] &&
                    color == modules[y + 1, x + 1])
                {
                    penalty += 3;
                }
            }
        }

        var darkCount = 0;
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                if (modules[y, x])
                {
                    darkCount++;
                }

                if (x <= size - 11 && IsFinderLikeHorizontal(modules, y, x))
                {
                    penalty += 40;
                }

                if (y <= size - 11 && IsFinderLikeVertical(modules, y, x))
                {
                    penalty += 40;
                }
            }
        }

        var total = size * size;
        var k = Math.Abs(darkCount * 20 - total * 10) / total;
        penalty += k * 10;
        return penalty;
    }

    private static bool IsFinderLikeHorizontal(bool[,] modules, int y, int x)
    {
        var p1 = modules[y, x] && !modules[y, x + 1] && modules[y, x + 2] && modules[y, x + 3] &&
                 modules[y, x + 4] && !modules[y, x + 5] && modules[y, x + 6] &&
                 !modules[y, x + 7] && !modules[y, x + 8] && !modules[y, x + 9] && !modules[y, x + 10];
        var p2 = !modules[y, x] && !modules[y, x + 1] && !modules[y, x + 2] && !modules[y, x + 3] &&
                 modules[y, x + 4] && !modules[y, x + 5] && modules[y, x + 6] &&
                 modules[y, x + 7] && modules[y, x + 8] && !modules[y, x + 9] && modules[y, x + 10];
        return p1 || p2;
    }

    private static bool IsFinderLikeVertical(bool[,] modules, int y, int x)
    {
        var p1 = modules[y, x] && !modules[y + 1, x] && modules[y + 2, x] && modules[y + 3, x] &&
                 modules[y + 4, x] && !modules[y + 5, x] && modules[y + 6, x] &&
                 !modules[y + 7, x] && !modules[y + 8, x] && !modules[y + 9, x] && !modules[y + 10, x];
        var p2 = !modules[y, x] && !modules[y + 1, x] && !modules[y + 2, x] && !modules[y + 3, x] &&
                 modules[y + 4, x] && !modules[y + 5, x] && modules[y + 6, x] &&
                 modules[y + 7, x] && modules[y + 8, x] && !modules[y + 9, x] && modules[y + 10, x];
        return p1 || p2;
    }

    private static void SetFunctionModule(bool[,] modules, bool[,] isFunction, int y, int x, bool dark)
    {
        modules[y, x] = dark;
        isFunction[y, x] = true;
    }

    private static void AppendBits(List<bool> bits, int value, int count)
    {
        for (var i = count - 1; i >= 0; i--)
        {
            bits.Add(((value >> i) & 1) != 0);
        }
    }
}
