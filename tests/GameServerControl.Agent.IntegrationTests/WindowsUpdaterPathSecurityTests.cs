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

        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "GscUpdaterPathTest-" + Guid.NewGuid().ToString("N"));
        var admin = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
        DirectorySecurity CreateDirectoryAcl()
        {
            var acl = new DirectorySecurity();
            acl.SetOwner(admin);
            acl.SetAccessRuleProtection(true, false);
            foreach (var sid in new[] { admin, system })
                acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
            return acl;
        }

        var rootInfo = new DirectoryInfo(root);
        rootInfo.Create(CreateDirectoryAcl());
        try
        {
            var install = new DirectoryInfo(Path.Combine(root, "installed"));
            install.Create(CreateDirectoryAcl());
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

            // SetAccessControl persists only modified descriptor sections.
            // Applying the same already-persisted FileSecurity/DirectorySecurity
            // object again need not rewrite its DACL. Capture the on-disk
            // descriptors and explicitly mark the access section modified.
            const AccessControlSections access = AccessControlSections.Access;
            var safeFileDacl = helper.GetAccessControl(access).GetSecurityDescriptorSddlForm(access);
            var safeRootDacl = rootInfo.GetAccessControl(access).GetSecurityDescriptorSddlForm(access);

            void RestoreFileDacl()
            {
                var restored = helper.GetAccessControl(access);
                restored.SetSecurityDescriptorSddlForm(safeFileDacl, access);
                helper.SetAccessControl(restored);
                Assert.Equal(safeFileDacl, helper.GetAccessControl(access).GetSecurityDescriptorSddlForm(access));
                Assert.True(WindowsUpdaterPathSecurity.TryValidate(helper.FullName, out var restoreError), restoreError);
            }

            void RestoreRootDacl()
            {
                var restored = rootInfo.GetAccessControl(access);
                restored.SetSecurityDescriptorSddlForm(safeRootDacl, access);
                rootInfo.SetAccessControl(restored);
                Assert.Equal(safeRootDacl, rootInfo.GetAccessControl(access).GetSecurityDescriptorSddlForm(access));
                Assert.True(WindowsUpdaterPathSecurity.TryValidate(helper.FullName, out var restoreError), restoreError);
            }

            var unsafeFile = helper.GetAccessControl();
            unsafeFile.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.WriteData, AccessControlType.Allow));
            helper.SetAccessControl(unsafeFile);
            Assert.False(WindowsUpdaterPathSecurity.TryValidate(helper.FullName, out _));
            RestoreFileDacl();

            // Creating other children of an ancestor is not permission to
            // replace an existing protected installation directory.
            var createSiblingAcl = rootInfo.GetAccessControl();
            createSiblingAcl.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.CreateDirectories, AccessControlType.Allow));
            rootInfo.SetAccessControl(createSiblingAcl);
            Assert.True(WindowsUpdaterPathSecurity.TryValidate(helper.FullName, out error), error);
            RestoreRootDacl();

            // Retain the stricter checks for write attributes and deletion.
            var unsafeAttributes = rootInfo.GetAccessControl();
            unsafeAttributes.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.WriteAttributes, AccessControlType.Allow));
            rootInfo.SetAccessControl(unsafeAttributes);
            Assert.False(WindowsUpdaterPathSecurity.TryValidate(helper.FullName, out _));
            RestoreRootDacl();

            // A protected child is not safe if its parent grants DELETE_CHILD.
            var unsafeRoot = rootInfo.GetAccessControl();
            unsafeRoot.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Allow));
            rootInfo.SetAccessControl(unsafeRoot);
            Assert.False(WindowsUpdaterPathSecurity.TryValidate(helper.FullName, out _));
            RestoreRootDacl();
            Assert.True(WindowsUpdaterPathSecurity.TryValidate(helper.FullName, out error), error);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
