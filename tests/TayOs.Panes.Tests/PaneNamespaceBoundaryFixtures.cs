using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

// Synthetic panes for PaneNamespaceBoundaryTests. Alpha and Beta are sibling pane namespaces under the shared
// TayOs.Panes.Tests.BoundaryFixtures root, compiled into one assembly like panes moved into TayOs.Panes.
namespace TayOs.Panes.Tests.BoundaryFixtures
{
    public interface SharedFixtureContract
    {
        int Value { get; }
    }
}

namespace TayOs.Panes.Tests.BoundaryFixtures.Layout
{
    // Shared layout under the fixture root, like TayOs.Components.Panes.Layout. It isn't a listed pane.
    public sealed class FixtureLayout : ComponentBase
    {
        [Parameter] public RenderFragment? ChildContent { get; set; }
    }
}

namespace TayOs.Panes.Tests.BoundaryFixtures.Beta
{
    public static class BetaCounter
    {
        public static int Count() => 1;
    }

    public sealed class BetaComponent : ComponentBase, SharedFixtureContract
    {
        public int Value => BetaCounter.Count();

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<Layout.FixtureLayout>(0);
            builder.CloseComponent();
        }
    }
}

namespace TayOs.Panes.Tests.BoundaryFixtures.Alpha
{
    public sealed class AlphaHelper
    {
        public int Twice(int value) => value * 2;
    }

    public sealed class AlphaUsesSharedContracts(SharedFixtureContract shared) : ComponentBase
    {
        private readonly List<SharedFixtureContract> _items = [shared];

        public int Total() => new AlphaHelper().Twice(_items.Sum(item => item.Value));

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<Layout.FixtureLayout>(0);
            builder.CloseComponent();
        }
    }

    public sealed class AlphaUsesBetaInLambda
    {
        public int Run()
        {
            Func<int> count = () => Beta.BetaCounter.Count();
            return count();
        }
    }

    public sealed class AlphaRendersBetaComponent : ComponentBase
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<Beta.BetaComponent>(0);
            builder.CloseComponent();
        }
    }
}
