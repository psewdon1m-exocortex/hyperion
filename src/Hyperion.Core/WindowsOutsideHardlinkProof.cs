using System.Buffers;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Hyperion.Core;

// A current, native-only absence witness. Never reclassifies historical UNKNOWN
// records as Outside and never supplies a baseline or authorizes a deletion.
internal sealed class WindowsOutsideHardlinkProof : IDisposable
{
    internal sealed class CapacityException(string message) : IOException(message);
    internal static string FailureCode(IOException error)=>error.Data["Hyperion.NativeProofFault"] as string??"NativeWitnessUnstable";
    internal static IOException ProofError(string code,string message)
    {var error=new IOException(message);error.Data["Hyperion.NativeProofFault"]=code;return error;}
    internal static bool IsInsideMembership(IOException error) => Equals(error.Data["Hyperion.OutsideProof"], "InsideMembership");
    private static IOException InsideMembership()
    {
        var error = new IOException("Hardlink has current inside membership.");
        error.Data["Hyperion.OutsideProof"] = "InsideMembership"; return error;
    }
    internal sealed record Claim(ushort Major,string Wire,long LastEventUsn,bool ClosedDeleted=false);
    private sealed record FileWitness(Claim Claim,SafeFileHandle? Handle,long Usn,uint Links,
        IReadOnlyList<(SafeFileHandle Handle,string Path)> Aliases);
    private readonly List<FileWitness> _files=[];
    private readonly Dictionary<string,IDisposable> _heldPaths=new(StringComparer.Ordinal);
    private readonly Dictionary<ulong,string> _parentPaths=[];
    private readonly List<SafeFileHandle> _parentHandles=[];
    private readonly SafeFileHandle _volume;
    private readonly LocalNamespaceRootProof _root;
    private readonly uint _maximumAliasesPerFile;
    private readonly Action? _afterCountRead;
    private bool _disposed;
    private WindowsOutsideHardlinkProof(LocalNamespaceRootProof root,uint maximumAliasesPerFile,Action? afterCountRead)
    {
        _root=root;
        _maximumAliasesPerFile=maximumAliasesPerFile;
        _afterCountRead=afterCountRead;
        _volume=Native.CreateFileW(@"\\?\Volume{"+root.VolumeGuid+"}",0,7,nint.Zero,3,0,nint.Zero);
        if(_volume.IsInvalid)throw Failure("OpenVolume");
    }
    internal static WindowsOutsideHardlinkProof Open(LocalNamespaceRootProof root,IReadOnlyList<Claim> claims,CancellationToken ct)
        =>OpenBounded(root,claims,256,ct);
    internal static WindowsOutsideHardlinkProof OpenReadOnlyHints(LocalNamespaceRootProof root,IReadOnlyList<Claim> claims,CancellationToken ct,Action? afterCountRead=null)
        =>OpenBounded(root,claims,1024,ct,afterCountRead);
    private static WindowsOutsideHardlinkProof OpenBounded(LocalNamespaceRootProof root,IReadOnlyList<Claim> claims,uint maximumAliasesPerFile,CancellationToken ct,Action? afterCountRead=null)
    {
        if(!OperatingSystem.IsWindows()||claims.Count is <1 or >128)throw new InvalidOperationException("Bounded native hardlink claims required.");
        var proof=new WindowsOutsideHardlinkProof(root,maximumAliasesPerFile,afterCountRead);
        try{foreach(var claim in claims){ct.ThrowIfCancellationRequested();proof.Add(claim,ct);}proof.Validate(ct);return proof;}
        catch{proof.Dispose();throw;}
    }
    private SafeFileHandle ById(Claim claim)
    {
        var bytes=Convert.FromHexString(claim.Wire);if(claim.Major is not(2 or 3)||bytes.Length!=(claim.Major==3?16:8))throw new InvalidDataException("Unknown native identity.");
        var id=new IdDescriptor{Size=24,Type=claim.Major==3?2:0,Low=BinaryPrimitives.ReadUInt64LittleEndian(bytes),High=claim.Major==3?BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(8)):0};
        return Native.OpenFileById(_volume,ref id,0x80,7,nint.Zero,0x00200000|0x02000000);
    }
    private void Add(Claim claim,CancellationToken ct)
    {
        var h=ById(claim);var aliases=new List<(SafeFileHandle,string)>();
        try
        {
            if(h.IsInvalid)
            {
                var error=Marshal.GetLastWin32Error();h.Dispose();
                // NTFS also returns INVALID_PARAMETER for a retired file ID.
                // That code alone is never absence: require a hash-validated
                // terminal DELETE|CLOSE in the retained journal for this exact
                // identity, with no later record through the applied cut.
                if(!Absent(error,claim))throw new Win32Exception(error);
                _files.Add(new(claim,null,0,0,aliases));return;
            }
            var info=Identity(h,claim);_afterCountRead?.Invoke();var usn=ReadUsn(h,claim);
            if(info.Links>_maximumAliasesPerFile)throw new CapacityException("Native hardlink alias budget requires full membership proof.");
            if(usn<claim.LastEventUsn||info.Links<1)throw ProofError("EvidenceOlderThanRetainedEvent","Native hardlink evidence does not cover the retained event.");
            CheckAliasBudget((int)info.Links);
            // Resolve the complete parent-ID/name list on this held identity.
            // Win32 path enumeration can return NOT_SUPPORTED for an otherwise
            // ordinary NTFS file; it is not evidence of absent membership.
            foreach(var candidate in NativeAliasPaths(h,info.Links,ct))
            {ct.ThrowIfCancellationRequested();HoldAlias(candidate,claim,aliases);}
            if(aliases.Count!=info.Links)throw ProofError("IncompleteHardlinkMembership","Incomplete hardlink membership.");
            CheckAliasBudget(aliases.Count);
            _files.Add(new(claim,h,usn,info.Links,aliases));
        }
        catch{h.Dispose();foreach(var (handle,_) in aliases)handle.Dispose();throw;}
    }
    private void CheckAliasBudget(int count)
    {if(_files.Sum(x=>x.Aliases.Count)+count>4096)throw new CapacityException("Native hardlink witness budget requires full membership proof.");}
    private void HoldPath(string path)
    {
        // These guards deny ancestry replacement until the WHOLE proof ends.
        // Reusing a held guard is not reusing an unprotected path observation.
        if(!_heldPaths.ContainsKey(path))_heldPaths.Add(path,WindowsBootstrapSourceCapture.HoldDirectoryPath(path));
    }
    private void HoldAlias(string candidate,Claim claim,List<(SafeFileHandle,string)> aliases)
    {
        HoldPath(Path.GetDirectoryName(candidate)!);
        var link=Native.CreateFileW(WindowsNativePath.ForFile(candidate),0x80,7,nint.Zero,3,0x02200000,nint.Zero);
        if(link.IsInvalid){var code=Marshal.GetLastWin32Error();link.Dispose();throw new Win32Exception(code,"OpenHardlinkAlias failed (Win32 "+code+").");}
        aliases.Add((link,candidate));Identity(link,claim);WindowsBootstrapSourceCapture.RequireHandlePath(link,candidate);
        var actual=FinalPath(link);
        if(actual.Equals(_root.RootPath,StringComparison.OrdinalIgnoreCase)||actual.StartsWith(_root.RootPath+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw InsideMembership();
    }
    private IReadOnlyList<string> NativeAliasPaths(SafeFileHandle file,uint links,CancellationToken ct)
    {
        const int maximumBytes=1024*536+8;
        var bytes=ArrayPool<byte>.Shared.Rent(maximumBytes);
        IReadOnlyList<NativeHardlinkNames.Entry> entries;
        try
        {
            var status=Native.NtQueryInformationFile(file,out var io,bytes,maximumBytes,46);
            if(status!=0)throw new Win32Exception((int)Native.RtlNtStatusToDosError(status),"Native hardlink proof QueryParentNames failed (NTSTATUS "+status.ToString("x8")+").");
            if(io.Information>maximumBytes)throw new InvalidDataException("Native hardlink response exceeds its buffer.");
            entries=NativeHardlinkNames.Parse(bytes.AsSpan(0,(int)io.Information),links);
        }
        catch(InvalidDataException error){error.Data["Hyperion.NativeOperation"]="QueryHardlinkNames";throw;}
        finally{ArrayPool<byte>.Shared.Return(bytes,clearArray:true);}
        var paths=new List<string>(entries.Count);
        foreach(var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            if(_parentPaths.TryGetValue(entry.Parent,out var heldPath))
            {paths.Add(Path.Combine(heldPath,entry.Name));continue;}
            var descriptor=new IdDescriptor{Size=24,Type=0,Low=entry.Parent};
            var parent=Native.OpenFileById(_volume,ref descriptor,0x80,7,nint.Zero,0x02200000);
            if(parent.IsInvalid){var code=Marshal.GetLastWin32Error();parent.Dispose();throw new Win32Exception(code,"OpenHardlinkParent failed (Win32 "+code+").");}
            _parentHandles.Add(parent);
            var id=Info(parent,18,24);
            if(!Native.GetFileInformationByHandle(parent,out var info))throw Failure("ReadParentIdentity");
            if(BinaryPrimitives.ReadUInt64LittleEndian(id)!=Convert.ToUInt64(_root.Handle.VolumeSerial64,16)
                ||info.Volume!=_root.Handle.LegacyVolumeSerial||(((ulong)info.IndexHigh<<32)|info.IndexLow)!=entry.Parent
                ||BinaryPrimitives.ReadUInt64LittleEndian(id.AsSpan(8))!=entry.Parent||BinaryPrimitives.ReadUInt64LittleEndian(id.AsSpan(16))!=0
                ||(info.Attributes&0x410)!=0x10)throw ProofError("HardlinkParentIdentityPolicy","Hardlink parent identity, volume or directory policy differs.");
            var path=FinalPath(parent);HoldPath(path);
            WindowsBootstrapSourceCapture.RequireHandlePath(parent,path);
            _parentPaths.Add(entry.Parent,path);
            paths.Add(Path.Combine(path,entry.Name));
        }
        return paths;
    }
    internal void Validate(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed,this);
        foreach(var file in _files)
        {
            ct.ThrowIfCancellationRequested();
            if(file.Handle is null)
            {using var absent=ById(file.Claim);if(!absent.IsInvalid||!Absent(Marshal.GetLastWin32Error(),file.Claim))throw ProofError("AbsentIdentityChanged","Absent identity changed during proof.");continue;}
            var current=Identity(file.Handle,file.Claim);
            if(current.Links!=file.Links||ReadUsn(file.Handle,file.Claim)!=file.Usn)throw ProofError("HardlinkChangedDuringProof","Hardlink changed during native absence proof.");
            foreach(var (handle,path) in file.Aliases){Identity(handle,file.Claim);WindowsBootstrapSourceCapture.RequireHandlePath(handle,path);}
        }
    }
    private static bool Absent(int error,Claim claim)=>error==2||error==87&&claim.ClosedDeleted;
    internal bool Covers(Claim claim)=>!_disposed&&_files.Any(x=>x.Claim==claim);
    internal object Evidence=>_files.Select(x=>new{x.Claim.Major,x.Claim.Wire,x.Claim.LastEventUsn,x.Claim.ClosedDeleted,x.Usn,x.Links,Absent=x.Handle is null,
        PathsSha256=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',x.Aliases.Select(a=>a.Path).Order(StringComparer.Ordinal)))))}).ToArray();
    private Legacy Identity(SafeFileHandle h,Claim claim)
    {
        var id=Info(h,18,24);if(!Native.GetFileInformationByHandle(h,out var legacy))throw Failure("ReadLegacyIdentity");
        var actual=claim.Major==3?Convert.ToHexStringLower(id.AsSpan(8,16)):Convert.ToHexStringLower(BitConverter.GetBytes(((ulong)legacy.IndexHigh<<32)|legacy.IndexLow));
        if(actual!=claim.Wire||BinaryPrimitives.ReadUInt64LittleEndian(id).ToString("x16")!=_root.Handle.VolumeSerial64||legacy.Volume!=_root.Handle.LegacyVolumeSerial
            ||(legacy.Attributes&(0x10|0x400|0x1000|0x40000|0x400000))!=0)throw ProofError("HardlinkFileIdentityPolicy","Hardlink native identity, volume or ordinary-file policy differs.");
        return legacy;
    }
    private static long ReadUsn(SafeFileHandle handle,Claim claim)
    {
        try
        {
        byte[] input=[2,0,3,0];var output=new byte[1024];
        if(!Native.DeviceIoControl(handle,0x900eb,input,4,output,(uint)output.Length,out var count,nint.Zero))throw Failure("ReadFileUsn");
        if(count<64)throw new InvalidDataException("Truncated native USN observation.");
        var major=BinaryPrimitives.ReadUInt16LittleEndian(output.AsSpan(4));if(major is not(2 or 3))throw new InvalidDataException("Unknown native USN observation.");
        var shift=major==3?16:0;if(count<64+shift)throw new InvalidDataException("Truncated native USN observation.");
        if(major==claim.Major&&Convert.ToHexStringLower(output.AsSpan(8,major==3?16:8))!=claim.Wire)throw new InvalidDataException("Native USN identity changed.");
        // Timestamp/Reason/SourceInfo are undefined for this read-only FSCTL.
        return BinaryPrimitives.ReadInt64LittleEndian(output.AsSpan(24+shift));
        }
        catch(InvalidDataException error){error.Data["Hyperion.NativeOperation"]="ReadFileUsn";throw;}
    }
    private static string FinalPath(SafeFileHandle h)
    {var b=new StringBuilder(4096);var n=Native.GetFinalPathNameByHandleW(h,b,(uint)b.Capacity,0);if(n==0||n>=b.Capacity)throw Failure("ReadFinalPath");var p=b.ToString();if(!p.StartsWith(@"\\?\",StringComparison.Ordinal)||p.StartsWith(@"\\?\UNC\",StringComparison.OrdinalIgnoreCase))throw new IOException("Nonlocal hardlink path.");return p[4..];}
    private static byte[] Info(SafeFileHandle h,int type,int size){var b=new byte[size];if(!Native.GetFileInformationByHandleEx(h,type,b,(uint)size))throw Failure("ReadIdentity");return b;}
    private static Win32Exception Failure(string operation){var error=Marshal.GetLastWin32Error();return new(error,"Native hardlink proof "+operation+" failed (Win32 "+error+").");}
    public void Dispose(){if(_disposed)return;_disposed=true;foreach(var f in _files){f.Handle?.Dispose();foreach(var (h,_)in f.Aliases)h.Dispose();}foreach(var h in _parentHandles)h.Dispose();foreach(var guard in _heldPaths.Values)guard.Dispose();_volume.Dispose();}
    [StructLayout(LayoutKind.Explicit,Size=24)]private struct IdDescriptor{[FieldOffset(0)]public uint Size;[FieldOffset(4)]public int Type;[FieldOffset(8)]public ulong Low;[FieldOffset(16)]public ulong High;}
    [StructLayout(LayoutKind.Sequential)]private readonly record struct Time(uint Low,uint High);
    [StructLayout(LayoutKind.Sequential)]private readonly record struct Legacy(uint Attributes,Time Created,Time Accessed,Time Written,uint Volume,uint SizeHigh,uint SizeLow,uint Links,uint IndexHigh,uint IndexLow);
    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]internal struct IoStatus{internal nint Status;internal nuint Information;}
        [DllImport("ntdll.dll")]internal static extern int NtQueryInformationFile(SafeFileHandle h,out IoStatus io,[Out]byte[] bytes,uint length,int type);
        [DllImport("ntdll.dll")]internal static extern uint RtlNtStatusToDosError(int status);
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]internal static extern SafeFileHandle CreateFileW(string path,uint access,uint share,nint security,uint creation,uint flags,nint template);
        [DllImport("kernel32.dll",SetLastError=true)]internal static extern SafeFileHandle OpenFileById(SafeFileHandle volume,ref IdDescriptor id,uint access,uint share,nint security,uint flags);
        [DllImport("kernel32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]internal static extern bool GetFileInformationByHandle(SafeFileHandle h,out Legacy info);
        [DllImport("kernel32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]internal static extern bool GetFileInformationByHandleEx(SafeFileHandle h,int type,[Out]byte[] bytes,uint size);
        [DllImport("kernel32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]internal static extern bool DeviceIoControl(SafeFileHandle h,uint code,byte[] input,uint inputLength,[Out]byte[] output,uint outputLength,out uint returned,nint overlap);
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]internal static extern uint GetFinalPathNameByHandleW(SafeFileHandle h,StringBuilder path,uint size,uint flags);
    }
}
