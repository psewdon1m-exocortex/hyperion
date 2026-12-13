using System.Buffers.Binary;
using System.Text;

namespace Hyperion.Core;

// FILE_LINKS_INFORMATION / FILE_LINK_ENTRY_INFORMATION, not a directory scan.
// A truncated list, unsupported status or malformed name cannot prove absence.
internal static class NativeHardlinkNames
{
    internal sealed record Entry(ulong Parent,string Name);
    internal static IReadOnlyList<Entry> Parse(ReadOnlySpan<byte> bytes,uint expected)
    {
        if(bytes.Length<8||bytes.Length>1024*536+8||expected is <1 or >1024
            ||BinaryPrimitives.ReadUInt32LittleEndian(bytes)!=bytes.Length)
            throw new InvalidDataException("Incomplete native hardlink parent list.");
        var actual=BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]);
        if(actual is <1 or >1024)throw new InvalidDataException("Invalid native hardlink count.");
        var entries=new List<Entry>((int)actual);var unique=new HashSet<Entry>();var at=8;
        for(var i=0;i<actual;i++)
        {
            if(at>bytes.Length-20)throw new InvalidDataException("Truncated hardlink parent entry.");
            var row=bytes[at..];var next=BinaryPrimitives.ReadUInt32LittleEndian(row);
            var parent=BinaryPrimitives.ReadUInt64LittleEndian(row[8..]);var chars=BinaryPrimitives.ReadUInt32LittleEndian(row[16..]);
            if(parent==0||chars is <1 or >255||20+chars*2>row.Length)
                throw new InvalidDataException("Invalid hardlink parent or name length.");
            string name;
            try{name=new UnicodeEncoding(false,false,true).GetString(row.Slice(20,(int)chars*2));}
            catch(DecoderFallbackException error){throw new InvalidDataException("Invalid hardlink name encoding.",error);}
            if(name is "." or ".."||name.IndexOfAny(['\\','/',':','\0','<','>','"','|','?','*'])>=0)
                throw new InvalidDataException("Hardlink name is not one ordinary basename.");
            var entry=new Entry(parent,name);if(!unique.Add(entry))throw new InvalidDataException("Duplicate native hardlink entry.");entries.Add(entry);
            if(i+1==actual){if(next!=0)throw new InvalidDataException("Unexpected hardlink suffix.");}
            else if(next<20+chars*2||next%8!=0||next>row.Length-20)throw new InvalidDataException("Invalid hardlink entry offset.");
            else at+=checked((int)next);
        }
        // Only a structurally complete native response can establish this
        // transient race. Malformed lists still fail closed as invalid data.
        if(actual!=expected)throw WindowsOutsideHardlinkProof.ProofError("HardlinkChangedDuringProof",
            $"Hardlink count changed during native proof (before {expected}, observed {actual}).");
        return entries;
    }
}
