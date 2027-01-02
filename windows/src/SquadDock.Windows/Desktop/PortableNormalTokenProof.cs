// SPDX-License-Identifier: AGPL-3.0-or-later
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace SquadDock.Windows.Desktop;

/// <summary>Read-only held normal process token proof. TOKEN_QUERY only;
/// never creates an impersonation token and never duplicates or elevates.</summary>
internal static class PortableNormalTokenProof
{
    internal static bool Verify(SafeProcessHandle process,string expectedSid,uint expectedSession)
        => Verify(process,expectedSid,expectedSession,out _);

    internal static bool Verify(SafeProcessHandle process,string expectedSid,uint expectedSession,out string diagnostic)
    {
        diagnostic="context";
        try
        {
            if(!OperatingSystem.IsWindows()||!Environment.Is64BitOperatingSystem||!Environment.Is64BitProcess||
                process.IsClosed||process.IsInvalid||expectedSession==0||!CanonicalOwnerSid(expectedSid))return false;
            diagnostic="open";
            if(!OpenProcessToken(process,8,out var token)){diagnostic+=":win32="+Marshal.GetLastWin32Error();return false;}
            using(token)
            {
                diagnostic="token-type";
                if(ReadTokenInt(token,8)!=1)return false;
                diagnostic="token-session";
                if(ReadTokenInt(token,12)!=expectedSession)return false;
                diagnostic="token-elevation";
                if(ReadTokenInt(token,20)!=0)return false;
                diagnostic="token-container";
                if(ReadTokenInt(token,29)!=0)return false;
                diagnostic="token-user";
                if(ReadTokenUser(token)!=expectedSid)return false;
                diagnostic="token-groups";
                var groups=ReadTokenGroups(token);
                bool Enabled(string sid)=>groups.Any(g=>g.Sid==sid&&(g.Attributes&0x14)==0x04);
                if(!Enabled("S-1-5-4")||!Enabled("S-1-5-11")||Enabled("S-1-5-32-544")||
                    groups.Any(g=>g.Sid is "S-1-5-6" or "S-1-5-18" or "S-1-5-19" or "S-1-5-20"))return false;
                diagnostic="verified";return true;
            }
        }
        catch(Exception ex)
        {
            diagnostic+=":"+ex.GetType().Name+(ex is Win32Exception w?":win32="+w.NativeErrorCode:"");
            return false;
        }
    }
    private static bool CanonicalOwnerSid(string sid)
    {
        var fields=sid.Split('-');
        return fields.Length==8&&fields[0]=="S"&&fields[1]=="1"&&
            ((fields[2]=="5"&&fields[3]=="21")||(fields[2]=="12"&&fields[3]=="1"))&&
            fields.Skip(4).All(x=>uint.TryParse(x,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var n)&&
                x==n.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
    private static string ReadTokenUser(SafeAccessTokenHandle token)
    {
        IntPtr buffer=ReadTokenBuffer(token,1,out int length);
        try
        {
            if(length<Marshal.SizeOf<SidAndAttributes>()) throw new InvalidDataException("Invalid token user.");
            return ReadBoundedSid(Marshal.PtrToStructure<SidAndAttributes>(buffer).Sid,buffer,length);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
    private static List<(string Sid,uint Attributes)> ReadTokenGroups(SafeAccessTokenHandle token)
    {
        IntPtr buffer=ReadTokenBuffer(token,2,out int length);
        try
        {
            if(length<sizeof(int)) throw new InvalidDataException("Invalid token group list.");
            int count=Marshal.ReadInt32(buffer), offset=Marshal.OffsetOf<TokenGroupsHeader>(nameof(TokenGroupsHeader.First)).ToInt32(), size=Marshal.SizeOf<SidAndAttributes>();
            if(count<0 || count>1024 || (long)offset+(long)count*size>length) throw new InvalidDataException("Invalid token group list bounds.");
            var groups=new List<(string,uint)>(count);
            for(int i=0;i<count;i++)
            {
                var group=Marshal.PtrToStructure<SidAndAttributes>(IntPtr.Add(buffer,offset+i*size));
                groups.Add((ReadBoundedSid(group.Sid,buffer,length),group.Attributes));
            }
            return groups;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
    private static string ReadBoundedSid(IntPtr sid,IntPtr buffer,int length)
    {
        long offset=sid.ToInt64()-buffer.ToInt64();
        if(offset<0 || offset>length-8) throw new InvalidDataException("Invalid token SID pointer.");
        int size=8+4*Marshal.ReadByte(sid,1);
        if(size>68 || offset+size>length) throw new InvalidDataException("Invalid token SID size.");
        byte[] binary=new byte[size]; Marshal.Copy(sid,binary,0,size);
        return new SecurityIdentifier(binary,0).Value;
    }
    private static IntPtr ReadTokenBuffer(SafeAccessTokenHandle token,int field,out int length)
    {
        _=GetTokenBuffer(token,field,IntPtr.Zero,0,out int required);
        if(required is <1 or >262144) throw new InvalidDataException("Invalid token query bounds.");
        IntPtr buffer=Marshal.AllocHGlobal(required);
        if(GetTokenBuffer(token,field,buffer,required,out length) && length>=1 && length<=required) return buffer;
        int error=Marshal.GetLastWin32Error(); Marshal.FreeHGlobal(buffer);
        throw new Win32Exception(error,"Could not query beta peer primary token.");
    }
    [StructLayout(LayoutKind.Sequential)] private struct SidAndAttributes { public IntPtr Sid; public uint Attributes; }
    [StructLayout(LayoutKind.Sequential)] private struct TokenGroupsHeader { public uint Count; public SidAndAttributes First; }
    private static int ReadTokenInt(SafeAccessTokenHandle token,int field)
    {
        if (!GetTokenInformation(token,field,out int value,sizeof(int),out int actual) || actual!=sizeof(int))
            throw new Win32Exception(Marshal.GetLastWin32Error(),"Could not query beta peer primary token.");
        return value;
    }

    [DllImport("advapi32.dll",SetLastError=true)] private static extern bool OpenProcessToken(SafeProcessHandle process,uint access,out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll",SetLastError=true)] private static extern bool GetTokenInformation(SafeAccessTokenHandle token,int informationClass,out int value,int length,out int returnedLength);
    [DllImport("advapi32.dll",EntryPoint="GetTokenInformation",SetLastError=true)] private static extern bool GetTokenBuffer(SafeAccessTokenHandle token,int informationClass,IntPtr buffer,int length,out int returnedLength);
}
