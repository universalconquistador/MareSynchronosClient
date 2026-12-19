namespace PlayerSync.Interop.Mitigations;

public sealed class MitigationsManager
{
    public MitigationsManager(SkeletonMappingFix skeletonMappingFix, AnimationBindGuard animationBindGuard, ShaderBufferGuard shaderBufferGuard, VfxPoolGuard vfxPoolGuard)
    {
        SkeletonMappingFix = skeletonMappingFix;
        AnimationBindGuard = animationBindGuard;
        ShaderBufferGuard = shaderBufferGuard;
        VfxPoolGuard = vfxPoolGuard;
    }

    public SkeletonMappingFix SkeletonMappingFix { get; }
    public AnimationBindGuard AnimationBindGuard { get; }
    public ShaderBufferGuard ShaderBufferGuard { get; }
    public VfxPoolGuard VfxPoolGuard { get; }
}
