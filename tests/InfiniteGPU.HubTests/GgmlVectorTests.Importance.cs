using System.Runtime.InteropServices;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Models;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class GgmlVectorTests
{
    // Digests from the unmodified dequantize_row_<type> functions in ggml/src/ggml-quants.c,
    // revision 237d04487aef89b40e1b564bda5843308ac71b48. Data comes from Samples below.
    // Normalize only signed zero before hashing the little-endian FP32 coefficients.
    [Theory]
    [InlineData(GgmlType.IQ2_XXS, "D2F3DBB92F98A07BE1007CB327F2FE89C6A6CB84D4A3B12840179A51DCB9A9AD")]
    [InlineData(GgmlType.IQ2_XS, "82DC10F059AC6D8E9538AD6ECB32BF3E136E3678E89A19BC8A85149229FB31E8")]
    [InlineData(GgmlType.IQ3_XXS, "BF6EB6264B7ED4E366A013817348AA08D25CDE2C40EFE8273826C30ED693331C")]
    [InlineData(GgmlType.IQ1_S, "8F1C6989C1D908D4962540D9DB3B4E2BEC0305CBD0F2EAFF7B1085E39E29C393")]
    [InlineData(GgmlType.IQ4_NL, "7399E938B055AA188F9DCBD0873A1BF51CFAA16DBDC3574E1C6C352B162146FA")]
    [InlineData(GgmlType.IQ3_S, "AB9E4C5C757076B904CB030E9CBD9C75590AED81ABEA41DBF7B6A8375F7B394B")]
    [InlineData(GgmlType.IQ2_S, "218183AB950FF7E4EEA616D9AA88B33FEF8E51D0F3A91120BC0D41DE8963A306")]
    [InlineData(GgmlType.IQ4_XS, "A18B5E30D18D7E0EFAAC5B079C68AD9F5AE09A3BA7E9AB90CDEEFEE47E5195B8")]
    [InlineData(GgmlType.IQ1_M, "A259BB164F70452985E1B4C9EC9B926A0F2C458A389CDAA6E7D570047C1C9312")]
    [InlineData(GgmlType.TQ1_0, "08749DA909B816F8880E795CB7E1A8FA55F0E23326B8A0C2A106DE1A7595031E")]
    [InlineData(GgmlType.TQ2_0, "1E42964F017A74154DE44146EF74A081F8436CF0ECC3E172808910CB6C9494ED")]
    [InlineData(GgmlType.Q1_0, "168696F1C5B50F46C2D9DD4ADDEEC3BBE35254394BD0E68AE539F1402DB1A6C4")]
    [InlineData(GgmlType.Q2_0, "5DE1DFC8D26FD440535CF4A9BBC95ABDC2B8F56FD9018D625CE08304A8F8B1C8")]
    [InlineData(GgmlType.PTQ1_0, "C29804AF4075FB6D1F54EC53F65896A34EB976940379A15D4C10FB20D92352FD")]
    public void ReconstructsGgmlReference(GgmlType type, string digest)
    {
        const int rows = 257;
        var block = GgmlBlock.For(type);
        byte[] source = Samples(type, block.Bytes, rows);
        float[] decoded = new float[block.Elements * rows];
        GgmlQuantization.Unpack(type, source, decoded);
        for (int i = 0; i < decoded.Length; i++)
            if (decoded[i] == 0) decoded[i] = 0;
        Assert.Equal(digest, Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(decoded.AsSpan()))));

        if (!GgmlVector.Supports(type)) return;
        float[] direct = new float[decoded.Length];
        GgmlVector.Unpack(type, source, direct);
        Assert.Equal(decoded, direct);
        var vector = Enumerable.Range(0, block.Elements).Select(i => (float)Math.Cos(i + .31)).ToArray();
        var output = new float[rows];
        GgmlVector.Multiply(type, source, vector, output);
        for (int i = 0; i < rows; i++)
        {
            double expected = 0, magnitude = 0;
            for (int j = 0; j < block.Elements; j++)
            {
                double term = (double)vector[j] * decoded[i * block.Elements + j];
                expected += term;
                magnitude += Math.Abs(term);
            }
            Assert.InRange(Math.Abs(output[i] - expected), 0, 1e-6 * Math.Max(magnitude, 1e-12));
        }
    }

    [Fact]
    public void DistributedScaleRejectsAnInvalidHalf()
    {
        var row = Samples(GgmlType.IQ1_M, 56, 1);
        row[53] |= 0xC0;
        row[55] |= 0x70;
        var values = new float[256];
        Assert.Throws<InvalidDataException>(() => GgmlQuantization.Unpack(GgmlType.IQ1_M, row, values));
        if (GgmlVector.Supports(GgmlType.IQ1_M))
            Assert.Throws<InvalidDataException>(() => GgmlVector.Unpack(GgmlType.IQ1_M, row, values));
    }

    private static byte[] Samples(GgmlType type, int stride, int count)
    {
        byte[] source = new byte[count * stride];
        uint state = 0x6E27D123;
        for (int i = 0; i < source.Length; i++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            source[i] = (byte)(state >> 24);
        }
        for (int i = 0; i < count; i++)
        {
            int scale = 0x1400 + (i * 193 % 0x2000) | (i & 1) << 15;
            int offset = i * stride;
            if (type == GgmlType.IQ1_M)
                for (int n = 0; n < 4; n++)
                {
                    int at = offset + 49 + 2 * n;
                    source[at] = (byte)((source[at] & 15) | ((scale >> (4 * n) & 15) << 4));
                }
            else
            {
                if (type is GgmlType.TQ1_0 or GgmlType.TQ2_0 or GgmlType.PTQ1_0) offset += stride - 2;
                source[offset] = (byte)(scale & 255);
                source[offset + 1] = (byte)(scale >> 8);
            }
        }
        return source;
    }
}
