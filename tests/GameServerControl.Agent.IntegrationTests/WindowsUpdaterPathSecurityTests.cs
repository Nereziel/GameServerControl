using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using GameServerControl.Shared;
using Xunit;

namespace GameServerControl.Agent.IntegrationTests;

public sealed class WindowsUpdaterPathSecurityTests
{
    [Fact]
    public void Trusted_helper_rejects_writable_file_and_replaceable_parent()
    {
        if (!OperatingSystem.IsWindows()) return;
        VerifyWindows();
    }

    [SupportedOSPlatform("windows")]
    private static void VerifyWindows()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            Assert.NotEqual("true", Environment.GetEnvironmentVariable("GITHUB_ACTIONS"));
            return;
        }

        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "GscUpdaterPathTest-" + Guid.NewGuid().ToString("N"));
        var admin = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
        var directoryAcl = new DirectorySecurity();
        directoryAcl.SetOwner(admin);
        directoryAcl.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { admin, system })
            directoryAcl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        directoryAcl.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute, AccessControlType.Allow));

        var rootInfo = new DirectoryInfo(root);
        rootInfo.Create(directoryAcl);
        try
        {
            var install = Directory.CreateDirectory(Path.Combine(root, "installed"));
            install.SetAccessControl(directoryAcl);
            var helper = new FileInfo(Path.Combine(install.FullName, "Update-GameServerControl.ps1"));
            File.WriteAllText(helper.FullName, "# fixture only");
            var fileAcl = new FileSecurity();
            fileAcl.SetOwner(admin);
            fileAcl.SetAccessRuleProtection(true, false);
            foreach (var sid in new[] { admin, system })
                fileAcl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
            fileAcl.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
            helper.SetAccessControl(fileAcl);
            Assert.True(WindowsUpdaterPathSecurity.TryValidate(helper.FullName, out var error), error);

            var unsafeFile = helper.GetAccessControl();
            unsafeFile.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.WriteData, AccessControlType.Allow));
            helper.SetAccessControl(unsafeFile);
            Assert.False(WindowsUpdaterPathSecurity.TryValidate(helper.FullName, out _));
            helper.SetAccessControl(fileAcl);

            // A protected child is not safe if its parent grants DELETE_CHILD.
            var unsafeRoot = rootInfo.GetAccessControl();
            unsafeRoot.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Allow));
            rootInfo.SetAccessControl(unsafeRoot);
            Assert.False(WindowsUpdaterPathSecurity.TryValidate(helper.FullName, out _));
            rootInfo.SetAccessControl(directoryAcl);
            Assert.True(WindowsUpdaterPathSecurity.TryValidate(helper.FullName, out error), error);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
