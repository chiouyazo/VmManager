using System.Text;

namespace VmManager.Agent.Services.Rdp;

public static class NtlmType2Builder
{
    private const string TargetName = "VMMANAGER";
    private const string DnsDomainName = "vmmanager.local";

    private const uint NegotiateUnicode = 0x00000001;
    private const uint RequestTarget = 0x00000004;
    private const uint NegotiateSign = 0x00000010;
    private const uint NegotiateSeal = 0x00000020;
    private const uint NegotiateNtlm = 0x00000200;
    private const uint NegotiateAlwaysSign = 0x00008000;
    private const uint TargetTypeDomain = 0x00010000;
    private const uint NegotiateExtendedSessionSecurity = 0x00080000;
    private const uint NegotiateTargetInfo = 0x00800000;
    private const uint NegotiateVersion = 0x02000000;
    private const uint Negotiate128 = 0x20000000;
    private const uint NegotiateKeyExch = 0x40000000;
    private const uint Negotiate56 = 0x80000000;

    // Flags the server always advertises in the CHALLENGE.
    private const uint ServerRequiredFlags =
        NegotiateUnicode
        | RequestTarget
        | NegotiateNtlm
        | NegotiateAlwaysSign
        | TargetTypeDomain
        | NegotiateTargetInfo
        | NegotiateVersion;

    // Flags echoed back from the client's NEGOTIATE. A strict NTLM stack (FreeRDP,
    // used by Mac RDP clients) aborts if the CHALLENGE doesn't confirm the
    // confidentiality/integrity it requested (notably NEGOTIATE_SEAL); Windows is
    // lenient. Echoing the client's flags keeps both happy.
    private const uint ClientEchoMask =
        NegotiateUnicode
        | NegotiateSign
        | NegotiateSeal
        | NegotiateExtendedSessionSecurity
        | NegotiateKeyExch
        | Negotiate128
        | Negotiate56;

    public static byte[] Build(byte[] serverChallenge, uint clientNegotiateFlags)
    {
        uint negotiateFlags = ServerRequiredFlags | (clientNegotiateFlags & ClientEchoMask);

        byte[] targetNameBytes = Encoding.Unicode.GetBytes(TargetName);
        byte[] targetInfo = BuildTargetInfo();

        int headerSize = 56;
        int targetNameOffset = headerSize;
        int targetInfoOffset = headerSize + targetNameBytes.Length;

        using MemoryStream stream = new MemoryStream();
        using BinaryWriter writer = new BinaryWriter(stream);

        writer.Write(Encoding.ASCII.GetBytes("NTLMSSP\0"));
        writer.Write(2);

        writer.Write((short)targetNameBytes.Length);
        writer.Write((short)targetNameBytes.Length);
        writer.Write(targetNameOffset);

        writer.Write(unchecked((int)negotiateFlags));
        writer.Write(serverChallenge);
        writer.Write(0L);

        writer.Write((short)targetInfo.Length);
        writer.Write((short)targetInfo.Length);
        writer.Write(targetInfoOffset);

        writer.Write((byte)10);
        writer.Write((byte)0);
        writer.Write((short)19041);
        writer.Write((short)0);
        writer.Write((byte)0);
        writer.Write((byte)15);

        writer.Write(targetNameBytes);
        writer.Write(targetInfo);

        return stream.ToArray();
    }

    private static byte[] BuildTargetInfo()
    {
        using MemoryStream stream = new MemoryStream();
        using BinaryWriter writer = new BinaryWriter(stream);

        byte[] domain = Encoding.Unicode.GetBytes(TargetName);
        writer.Write((short)2);
        writer.Write((short)domain.Length);
        writer.Write(domain);

        byte[] computer = Encoding.Unicode.GetBytes(TargetName);
        writer.Write((short)1);
        writer.Write((short)computer.Length);
        writer.Write(computer);

        byte[] dnsDomain = Encoding.Unicode.GetBytes(DnsDomainName);
        writer.Write((short)4);
        writer.Write((short)dnsDomain.Length);
        writer.Write(dnsDomain);

        byte[] dnsComputer = Encoding.Unicode.GetBytes(DnsDomainName);
        writer.Write((short)3);
        writer.Write((short)dnsComputer.Length);
        writer.Write(dnsComputer);

        byte[] timestamp = BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc());
        writer.Write((short)7);
        writer.Write((short)8);
        writer.Write(timestamp);

        writer.Write((short)0);
        writer.Write((short)0);

        return stream.ToArray();
    }
}
