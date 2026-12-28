namespace PullPing.Tests;

public sealed class UpdateGroupsTests
{
    [Fact]
    public void TestEveryChoiceIsInExactlyOneGroup()
    {
        var grouped = RawValue.All<UpdateGroup>().SelectMany(x => x.Kinds);
        Assert.Equal(grouped.ToValueSet().Count, grouped.Count());
        Assert.Equal(UpdateRules.Choices.ToValueSet(), grouped.ToValueSet());
    }
}
