using FluentAssertions;
using SqlXmlAnalyzer.Core.Configuration;

namespace SqlXmlAnalyzer.Tests;

public class EnhancementAvailabilityTests
{
    [Theory]
    [InlineData(null, null, true, true)]
    [InlineData("1", null, false, true)]
    [InlineData(null, "1", true, false)]
    [InlineData("true", "TRUE", false, false)]
    [InlineData("0", " false ", true, true)]
    [InlineData("typo", "1", false, false)]
    [InlineData(" ", "0", true, true)]
    public void Read_DisablesOnlineEntriesIndependently(string? collection, string? experiments, bool expectedCollection, bool expectedExperiments)
    {
        var settings = EnhancementAvailability.Read(name => name == EnhancementAvailability.CollectionVariable ? collection : experiments);
        settings.CollectionEnabled.Should().Be(expectedCollection);
        settings.ExperimentsEnabled.Should().Be(expectedExperiments);
    }
}
