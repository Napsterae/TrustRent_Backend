using Microsoft.Extensions.Configuration;

namespace TrustRent.Modules.Leasing.Storage;

public static class RailwayStorage
{
    // An absolute path can still belong to an ephemeral container filesystem.
    public static void RequireMountedDirectory(IConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(configuration["RAILWAY_PROJECT_ID"])) return;
        var mount = configuration["RAILWAY_VOLUME_MOUNT_PATH"];
        var root = configuration["Storage:ContractPath"];
        if (string.IsNullOrWhiteSpace(mount) || string.IsNullOrWhiteSpace(root) ||
            !Path.IsPathFullyQualified(mount) || !Directory.Exists(mount) || !Path.IsPathFullyQualified(root))
            throw new InvalidOperationException("Configure S3 or a Railway volume with an absolute contract directory.");
        var relative = Path.GetRelativePath(mount, root);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar))
            throw new InvalidOperationException("The contract directory must be on the mounted Railway volume.");
        var current = mount;
        foreach (var part in relative.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            if (new DirectoryInfo(current).LinkTarget != null)
                throw new InvalidOperationException("Linked directories are not supported for the contract volume.");
        }
    }
}
