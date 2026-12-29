using TayOs.Mountains;

namespace TayOs.Components.Panes.Ski;

/// <summary>
/// Shows measured snow depth on resorts with an <see cref="ISnowDepthFeature"/>, after forecast regions, so a card reads
/// from what's coming to what's on the ground.
/// </summary>
public sealed class SkiSnowDepthCardRegion() : SkiResortCardRegion<ISnowDepthFeature, SkiSnowDepthRegion>("snow-depth", order: 20);
