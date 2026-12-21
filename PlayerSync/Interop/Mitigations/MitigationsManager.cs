namespace PlayerSync.Interop.Mitigations;

public sealed class MitigationsManager
{
    public MitigationsManager(SkeletonMappingFix skeletonMappingFix, AnimationBindGuard animationBindGuard, AnimationQueueGuard animationQueueGuard, ShaderBufferGuard shaderBufferGuard, VfxPoolGuard vfxPoolGuard)
    {
        SkeletonMappingFix = skeletonMappingFix;
        AnimationBindGuard = animationBindGuard;
        AnimationQueueGuard = animationQueueGuard;
        ShaderBufferGuard = shaderBufferGuard;
        VfxPoolGuard = vfxPoolGuard;
    }

    public SkeletonMappingFix SkeletonMappingFix { get; }
    public AnimationBindGuard AnimationBindGuard { get; }
    public AnimationQueueGuard AnimationQueueGuard { get; }
    public ShaderBufferGuard ShaderBufferGuard { get; }
    public VfxPoolGuard VfxPoolGuard { get; }
}
