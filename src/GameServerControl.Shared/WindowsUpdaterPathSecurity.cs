using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace GameServerControl.Shared;

/// <summary>Fail closed before executing an elevated updater from a local path.</summary>
public static class WindowsUpdaterPathSecurity
{
    private static readonly HashSet<string> TrustedSids = new(StringComparer.Ordinal)
    {
        "S-1-5-18", // SYSTEM
        "S-1-5-32-544", // Administrators
        "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464" // TrustedInstaller
    };

    // GenericAll/GenericWrite, delete, write DACL/owner, delete child,
    // write attributes/extended attributes. Direct helper/parent also may
    // not grant untrusted add/write file or subdirectory rights.
    private const int AncestorMutationMask = 0x500D0150;
    private const int DirectMutationMask = AncestorMutationMask | 0x6;

    public static bool TryValidate(string helper, out string error)
    {
        error = "";
        if (!OperatingSystem.IsWindows())
        {
            error = "Windows updater path verification is Windows-only.";
            return false;
        }
        try
        {
            ValidateWindowsPath(helper);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            error = "Updater path is unsafe or could not be verified. Run a verified installer manually after checking the path. " + ex.Message;
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void ValidateWindowsPath(string helper)
    {
        if (!Path.IsPathFullyQualified(helper))
            throw new InvalidOperationException("Updater path must be absolute.");
        var current = Path.GetFullPath(helper);
        var root = Path.GetPathRoot(current);
        if (root is null || root.Length != 3 || root[1] != ':' || root[2] != '\\')
            throw new InvalidOperationException("Updater path must be on a local drive.");

        var depth = 0;
        while (true)
        {
            var attributes = File.GetAttributes(current);
            if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                ((attributes & FileAttributes.Directory) != 0) != (depth != 0))
                throw new InvalidOperationException($"Unexpected path type or reparse point: {current}");

            FileSystemSecurity security = depth == 0
                ? new FileInfo(current).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner)
                : new DirectoryInfo(current).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
            var raw = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
            if (raw.Owner is null || !TrustedSids.Contains(raw.Owner.Value) || raw.DiscretionaryAcl is null)
                throw new InvalidOperationException($"Untrusted owner or unrestricted ACL: {current}");

            var mask = depth <= 1 ? DirectMutationMask : AncestorMutationMask;
            foreach (GenericAce ace in raw.DiscretionaryAcl)
            {
                if (ace is not CommonAce common || common.IsCallback ||
                    common.AceQualifier is not (AceQualifier.AccessAllowed or AceQualifier.AccessDenied))
                    throw new InvalidOperationException($"Unsupported ACL entry: {current}");
                if ((common.AceFlags & AceFlags.InheritOnly) != 0) continue;
                if (common.AceQualifier == AceQualifier.AccessAllowed &&
                    !TrustedSids.Contains(common.SecurityIdentifier.Value) && (common.AccessMask & mask) != 0)
                    throw new InvalidOperationException($"Untrusted account can modify or replace: {current}; SID {common.SecurityIdentifier.Value}; access mask 0x{common.AccessMask:X8}");
            }

            var parent = Directory.GetParent(current);
            if (parent is null) break;
            current = parent.FullName;
            depth++;
        }
    }
}
