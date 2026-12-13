using System.Buffers.Binary;
using System.Text;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class NativeHardlinkNamesTests
{
    private static byte[] List()
    {
        var b=new byte[60];BinaryPrimitives.WriteUInt32LittleEndian(b,60);BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4),2);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8),24);BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(16),123);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(24),1);Encoding.Unicode.GetBytes("a",b.AsSpan(28));
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(40),456);BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(48),4);Encoding.Unicode.GetBytes("b.md",b.AsSpan(52));return b;
    }
    [Fact]
    public void FullParentIdentityAndCharacterLengthArePreserved()
    {var entries=NativeHardlinkNames.Parse(List(),2);Assert.Equal(new NativeHardlinkNames.Entry(123,"a"),entries[0]);Assert.Equal(new NativeHardlinkNames.Entry(456,"b.md"),entries[1]);}
    [Theory]
    [InlineData(1u)][InlineData(3u)]
    public void ACompleteListWhoseCountChangedIsRetryableRatherThanCorrupt(uint before)
    {
        var error=Assert.IsAssignableFrom<IOException>(Record.Exception(()=>NativeHardlinkNames.Parse(List(),before)));
        Assert.Equal("HardlinkChangedDuringProof",WindowsOutsideHardlinkProof.FailureCode(error));
    }
    [Theory]
    [InlineData("truncated")][InlineData("count")][InlineData("needed")][InlineData("offset")][InlineData("parent")]
    [InlineData("length")][InlineData("suffix")][InlineData("escape")][InlineData("encoding")][InlineData("duplicate")]
    public void IncompleteAmbiguousAndEscapingListsNeverProveOutside(string kind)
    {
        var b=List();switch(kind)
        {
            case "truncated":b=b[..^1];break;
            case "count":b[4]=1;break;
            case "needed":b[0]=61;break;
            case "offset":b[8]=8;break;
            case "parent":Array.Clear(b,16,8);break;
            case "length":b[24]=255;break;
            case "suffix":b[32]=24;break;
            case "escape":b[28]=(byte)'/';break;
            case "encoding":b[29]=0xd8;break;
            case "duplicate":BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(40),123);b[48]=1;b[52]=(byte)'a';break;
        }
        Assert.Throws<InvalidDataException>(()=>NativeHardlinkNames.Parse(b,2));
    }
}
