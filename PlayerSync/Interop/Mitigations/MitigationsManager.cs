namespace PlayerSync.Interop.Mitigations;

public sealed class MitigationsManager
{
    public MitigationsManager(SkeletonMappingFix skeletonMappingFix, AnimationBindGuard animationBindGuard, ShaderBufferGuard shaderBufferGuard)
    {
        SkeletonMappingFix = skeletonMappingFix;
        AnimationBindGuard = animationBindGuard;
        ShaderBufferGuard = shaderBufferGuard;
    }

    public SkeletonMappingFix SkeletonMappingFix { get; }
    public AnimationBindGuard AnimationBindGuard { get; }
    public ShaderBufferGuard ShaderBufferGuard { get; }
}
