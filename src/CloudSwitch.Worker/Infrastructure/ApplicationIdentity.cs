using CloudSwitch.Contracts;

namespace CloudSwitch.Worker.Infrastructure;

public static class ApplicationIdentity
{
    public static string For(DeploymentSpecification specification)
        => specification.TargetConfigurationId is { } targetId && specification.TargetConfigurationRevision is { } revision
            ? $"{specification.ContainerImage}#{targetId:D}/{revision}"
            : specification.ContainerImage;
}
