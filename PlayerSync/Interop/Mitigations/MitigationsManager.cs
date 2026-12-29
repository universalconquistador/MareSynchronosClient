namespace PlayerSync.Interop.Mitigations;

public sealed class MitigationsManager
{
    public MitigationsManager(SkeletonMappingFix skeletonMappingFix, AnimationBindGuard animationBindGuard, AnimationQueueGuard animationQueueGuard)
    {
        SkeletonMappingFix = skeletonMappingFix;
        AnimationBindGuard = animationBindGuard;
        AnimationQueueGuard = animationQueueGuard;
    }

    public SkeletonMappingFix SkeletonMappingFix { get; }
    public AnimationBindGuard AnimationBindGuard { get; }
    public AnimationQueueGuard AnimationQueueGuard { get; }
}
