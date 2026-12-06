namespace NodeRunner.Data.Hashing;

// Jenkins "one-at-a-time" hash, used by the game to identify names (models, scenario types, files...). The game
// lower-cases names before hashing.
public static class Joaat
{
    public static uint Hash(string text) => Finish(Mix(0, text));

    // Hash(a + b) = Finish(Mix(Mix(0, a), b)): the start of a name hashed once for several endings.
    internal static uint Mix(uint hash, ReadOnlySpan<char> text)
    {
        foreach (char c in text)
        {
            hash += (byte)char.ToLowerInvariant(c);
            hash += hash << 10;
            hash ^= hash >> 6;
        }
        return hash;
    }

    internal static uint Finish(uint hash)
    {
        hash += hash << 3;
        hash ^= hash >> 11;
        hash += hash << 15;
        return hash;
    }
}
