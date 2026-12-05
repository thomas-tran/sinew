using System.Collections.Immutable;
using System.Linq;

namespace Sinew.Generators.Tests;

/// <summary>The generator pipeline relies on value equality of its facts, so the array wrapper must provide it.</summary>
public class EquatableArrayTests
{
    [Fact]
    public void Arrays_with_the_same_items_are_equal_and_share_a_hash_code()
    {
        var a = new[] { "x", "y" }.ToEquatableArray();
        var b = new[] { "x", "y" }.ToEquatableArray();

        Assert.True(a.Equals(b));
        Assert.True(a.Equals((object)b));
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
    }

    [Fact]
    public void Arrays_with_different_items_or_length_are_not_equal()
    {
        var a = new[] { "x", "y" }.ToEquatableArray();

        Assert.False(a.Equals(new[] { "x", "z" }.ToEquatableArray()));
        Assert.False(a.Equals(new[] { "x" }.ToEquatableArray()));
        Assert.False(a.Equals("not an array"));
    }

    [Fact]
    public void Default_array_behaves_as_empty()
    {
        EquatableArray<string> unset = default;

        Assert.Equal(0, unset.Count);
        Assert.Empty(unset);
        Assert.True(unset.Equals(EquatableArray<string>.Empty));
        Assert.Equal("y", new[] { "x", "y" }.ToEquatableArray()[1]);
    }

    [Fact]
    public void Enumeration_preserves_order() =>
        Assert.Equal(["a", "b", "c"], new[] { "a", "b", "c" }.ToEquatableArray().ToArray());

    [Fact]
    public void Wrapping_an_immutable_array_exposes_its_items() =>
        Assert.Equal(2, new EquatableArray<string>(ImmutableArray.Create("a", "b")).Count);
}
