using Vein.Compiler.Ir;
using Xunit;

namespace Vein.Tests;

// A map read repeatedly finds a key through an index instead of walking its entries (VeinMap.IndexOf). The index
// must answer exactly what the walk answered: numbers equal by value whatever their type, a number never equal to
// its text, a missing key reading as the zero, and the first of two equal keys when a map was built with both.
public class VeinMapIndexTests
{
    private static VeinMap Big(int n)
    {
        var m = new VeinMap(0L);
        for (int i = 0; i < n; i++) m = m.With("k" + i, (long)i);
        return m;
    }

    [Fact]
    public void ALargeMapAnswersTheSameBeforeAndAfterItsIndexIsBuilt()
    {
        var m = Big(2000);
        // The first lookups walk; later ones use the index. Every one must agree.
        for (int round = 0; round < 6; round++)
        {
            Assert.Equal(0L, m["k0"]);
            Assert.Equal(1999L, m["k1999"]);
            Assert.Equal(1234L, m["k1234"]);
            Assert.True(m.ContainsKey("k777"));
            Assert.False(m.ContainsKey("k2000"));
            Assert.Equal(0L, m["missing"]);   // the zero
        }
    }

    [Fact]
    public void NumbersAreOneKeyWhateverTheirTypeAndNeverTheirText()
    {
        var m = new VeinMap("");
        for (int i = 0; i < 100; i++) m = m.With((long)i, "n" + i);
        m = m.With("7", "text seven");
        for (int round = 0; round < 6; round++)
        {
            Assert.Equal("n7", m[7L]);
            Assert.Equal("n7", m[7]);
            Assert.Equal("n7", m[7.0]);
            Assert.Equal("text seven", m["7"]);
            Assert.False(m.ContainsKey(7.5));
            Assert.False(m.ContainsKey(null));
        }
    }

    [Fact]
    public void AChangedMapIsANewMapWithItsOwnAnswers()
    {
        var m = Big(500);
        for (int i = 0; i < 5; i++) Assert.Equal(42L, m["k42"]);   // m's index is built
        var changed = m.With("k42", 4200L).Without("k43").With("new", 1L);
        for (int i = 0; i < 5; i++)
        {
            Assert.Equal(4200L, changed["k42"]);
            Assert.False(changed.ContainsKey("k43"));
            Assert.Equal(1L, changed["new"]);
            // …and the map it was made from is as it was.
            Assert.Equal(42L, m["k42"]);
            Assert.Equal(43L, m["k43"]);
            Assert.False(m.ContainsKey("new"));
        }
        // A replaced key keeps its place; a new one goes last.
        Assert.Equal("k42", changed.Entries[42].Key);
        Assert.Equal("new", changed.Entries[^1].Key);
    }

    [Fact]
    public void HasAnswersTheSameThroughTheIndexAsThroughTheWalk()
    {
        var text = Big(2000);
        for (int round = 0; round < 6; round++)
        {
            Assert.True(CollectionRules.Holds(text, "k1500"));
            Assert.False(CollectionRules.Holds(text, "k2000"));
            Assert.False(CollectionRules.Holds(text, 5L));
        }
        var numbers = new VeinMap("");
        for (int i = 0; i < 100; i++) numbers = numbers.With((long)i, "n" + i);
        for (int round = 0; round < 6; round++)
        {
            Assert.True(CollectionRules.Holds(numbers, 7L));
            Assert.True(CollectionRules.Holds(numbers, 7.0));
            Assert.True(CollectionRules.Holds(numbers, "7"));     // has compares loosely: the walk still answers this
            Assert.False(CollectionRules.Holds(numbers, 100L));
        }
        Assert.False(CollectionRules.Holds(new VeinMap(0L), "anything"));
    }
}
