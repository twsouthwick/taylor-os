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

    [AttributeUsage(AttributeTargets.All)]
    public sealed class SharedTypesAttribute(params Type[] types) : Attribute
    {
        public Type[] Types { get; } = types;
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

    public sealed class BetaException : Exception;

    public sealed class BetaArrayTarget;

    [AttributeUsage(AttributeTargets.Event)]
    public sealed class BetaEventAttribute : Attribute;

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

    // Beta appears only as an element of a shared attribute's Type[] argument.
    [SharedTypes(typeof(Beta.BetaArrayTarget))]
    public sealed class AlphaNamesBetaInAttributeArray;

    // Beta appears only as an attribute on the event itself, not on its backing field or accessors.
    public sealed class AlphaAttributesEventWithBeta
    {
        [Beta.BetaEvent]
        public event Action? Changed
        {
            add { }
            remove { }
        }
    }

    // Beta appears only in the method's exception-handling clause table.
    public sealed class AlphaCatchesBetaException
    {
        public int Run(Action action)
        {
            try
            {
                action();
                return 1;
            }
            catch (Beta.BetaException)
            {
                return 0;
            }
        }
    }
}
