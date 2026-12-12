using System.Security.AccessControl;
using System.Security.Principal;

namespace AiOrchestration.Contracts.Security;

#pragma warning disable CA1416 // Every public entry point rejects non-Windows callers before using Windows ACL APIs.
public static class CurrentUserFileAccess
{
    private const FileSystemRights ReadRights =
        FileSystemRights.ReadData
        | FileSystemRights.ReadAttributes
        | FileSystemRights.ReadExtendedAttributes
        | FileSystemRights.ReadPermissions;

    public static void EnsureProtectedDirectory(string path)
    {
        EnsureWindows();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var directory = new DirectoryInfo(path);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            GetCurrentUserSid(),
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        // A concurrent discovery must never observe a newly created directory with inherited permissions.
        directory.Create(security);
        directory.SetAccessControl(security);
    }

    public static void ProtectFile(string path)
    {
        EnsureWindows();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            GetCurrentUserSid(),
            FileSystemRights.FullControl,
            AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);
    }

    public static bool IsProtectedFileForCurrentUser(string path)
    {
        EnsureWindows();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var security = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
        return HasCurrentUserOnlyReadAccess(security);
    }

    public static bool IsProtectedDirectoryForCurrentUser(string path)
    {
        EnsureWindows();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var security = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access);
        return HasCurrentUserOnlyReadAccess(security);
    }

    public static void DemandProtectedDirectoryForCurrentUser(string path)
    {
        if (!IsProtectedDirectoryForCurrentUser(path))
        {
            throw new UnauthorizedAccessException("The Local Host discovery directory is not protected for the current user.");
        }
    }

    public static void DemandProtectedFileForCurrentUser(string path)
    {
        if (!IsProtectedFileForCurrentUser(path))
        {
            throw new UnauthorizedAccessException("The Local Host discovery file is not protected for the current user.");
        }
    }

    private static bool HasCurrentUserOnlyReadAccess(FileSystemSecurity security)
    {
        var currentUser = GetCurrentUserSid();
        if (!security.AreAccessRulesProtected)
        {
            return false;
        }

        var grantsRead = false;
        foreach (FileSystemAccessRule rule in security.GetAccessRules(
                     includeExplicit: true,
                     includeInherited: true,
                     typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow)
            {
                continue;
            }

            if (rule.IdentityReference != currentUser)
            {
                return false;
            }

            grantsRead |= (rule.FileSystemRights & ReadRights) != 0;
        }

        return grantsRead;
    }

    private static SecurityIdentifier GetCurrentUserSid() =>
        WindowsIdentity.GetCurrent().User
        ?? throw new InvalidOperationException("The current Windows user does not have a security identifier.");

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Local Host discovery file protection requires Windows.");
        }
    }
}
#pragma warning restore CA1416
