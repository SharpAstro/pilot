using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The one reader of design ids (#1502): three shapes, one written form.</summary>
public sealed class DesignIdTextTests
{
    [Theory]
    [InlineData("DSN-3", "DSN-3", DesignIdShape.Local)]
    [InlineData("dsn-3", "DSN-3", DesignIdShape.Local)]
    [InlineData("TIA-DSN3", "TIA-DSN3", DesignIdShape.RepoRelative)]
    [InlineData("tia-dsn3", "TIA-DSN3", DesignIdShape.RepoRelative)]
    [InlineData("PIL-DSN12", "PIL-DSN12", DesignIdShape.RepoRelative)]
    [InlineData("GH-SharpAstro-pilot-9", "GH-SharpAstro-pilot-9", DesignIdShape.Mirror)]
    [InlineData("GH-DSN3", "GH-DSN3", DesignIdShape.RepoRelative)]
    public void AnIdIsAcceptedAndNormalisedToItsWrittenForm(string id, string written, DesignIdShape shape)
    {
        DesignIdText.TryParse(id, out var got, out _, out _).ShouldBeTrue();
        got.ShouldBe(shape);
        DesignIdText.Normalise(id).ShouldBe(written);
    }

    [Theory]
    [InlineData("DSN-0")]
    [InlineData("DSN-")]
    [InlineData("TIA-DSN")]
    [InlineData("TIADSN3")]
    [InlineData("TIA-DSN-3")]
    [InlineData("TIA2123c1")]
    [InlineData("c12")]
    [InlineData("disk")]
    [InlineData("")]
    public void AnythingElseIsRefused(string id)
    {
        DesignIdText.IsDesignId(id).ShouldBeFalse();
        DesignIdText.Normalise(id).ShouldBeNull();
    }

    [Fact]
    public void TheBuildersGiveTheWrittenForms()
    {
        DesignIdText.Local(3).ShouldBe("DSN-3");
        DesignIdText.RepoRelative("tia", 3).ShouldBe("TIA-DSN3");
    }
}
