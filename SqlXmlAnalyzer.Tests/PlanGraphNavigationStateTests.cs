using System.Collections.Immutable;
using FluentAssertions;
using SqlXmlAnalyzer.Core.Models;
using SqlXmlAnalyzer.Core.Services;

namespace SqlXmlAnalyzer.Tests;

public sealed class PlanGraphNavigationStateTests
{
    [Fact]
    public void Back_RestoresFullSelectionIdentityViewportModeAndTemporaryFoldExceptions()
    {
        var key = new PlanOperatorKey(new(new(new("document", 2), 3), 4), "0", 7);
        var initial = new PlanGraphNavigationEntry(PlanGraphReadingMode.Overview, key, key,
            new(0.15, 234, 876), ImmutableHashSet.Create(key));
        var reading = initial with { Mode = PlanGraphReadingMode.Branch, Viewport = new(1, 34, 76), TemporaryExpanded = ImmutableHashSet<PlanOperatorKey>.Empty };
        var state = new PlanGraphNavigationState();
        state.Reset(initial);
        long revision = state.Navigate(initial, reading);
        state.CanGoBack.Should().BeTrue();
        state.GoBack().Should().Be(initial);
        state.Revision.Should().BeGreaterThan(revision);
        state.CanGoBack.Should().BeFalse();
    }

    [Fact]
    public void NewSource_DeletesOldHistoryAndInvalidatesItsRevision()
    {
        var entry = new PlanGraphNavigationEntry(PlanGraphReadingMode.Branch, null, null, new(1, 0, 0), ImmutableHashSet<PlanOperatorKey>.Empty);
        var state = new PlanGraphNavigationState();
        state.Reset(entry);
        long revision = state.Navigate(entry, entry with { Mode = PlanGraphReadingMode.Overview });
        state.Reset(null);
        state.GoBack().Should().BeNull();
        state.Current.Should().BeNull();
        state.Revision.Should().BeGreaterThan(revision);
    }
}
