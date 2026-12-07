using System;
using System.Collections.Generic;

/// <summary>
/// A set of countries as one number, bit N for the country whose Id is N: the map has 53, so a whole
/// question about the board ("where may Germany build") is a handful of bit operations, not a sweep.
/// </summary>
public readonly struct CountrySet : IEquatable<CountrySet>
{
    public const int Capacity = 128;

    private readonly UInt128 _bits;

    private CountrySet(UInt128 bits) => _bits = bits;

    public static CountrySet Empty => default;

    public static CountrySet Of(int countryId) => new(UInt128.One << countryId);

    public static CountrySet Of(IEnumerable<int> countryIds)
    {
        UInt128 bits = 0;
        foreach (int id in countryIds) bits |= UInt128.One << id;
        return new(bits);
    }

    public bool IsEmpty => _bits == 0;
    public int Count => (int)UInt128.PopCount(_bits);
    public bool Has(int countryId) => (_bits & (UInt128.One << countryId)) != 0;
    public bool Overlaps(CountrySet other) => (_bits & other._bits) != 0;

    public CountrySet With(int countryId) => new(_bits | (UInt128.One << countryId));
    public CountrySet Without(int countryId) => new(_bits & ~(UInt128.One << countryId));

    public static CountrySet operator |(CountrySet a, CountrySet b) => new(a._bits | b._bits);
    public static CountrySet operator &(CountrySet a, CountrySet b) => new(a._bits & b._bits);
    /// <summary>Every country not in <paramref name="a"/>: intersect with the map's countries before listing it.</summary>
    public static CountrySet operator ~(CountrySet a) => new(~a._bits);
    public static bool operator ==(CountrySet a, CountrySet b) => a._bits == b._bits;
    public static bool operator !=(CountrySet a, CountrySet b) => a._bits != b._bits;

    public bool Equals(CountrySet other) => _bits == other._bits;
    public override bool Equals(object obj) => obj is CountrySet other && Equals(other);
    public override int GetHashCode() => _bits.GetHashCode();
    public override string ToString() => "{" + string.Join(",", Ids()) + "}";

    /// <summary>The ids in ascending order, without allocating.</summary>
    public Enumerator GetEnumerator() => new(_bits);

    public List<int> Ids()
    {
        List<int> ids = new(Count);
        foreach (int id in this) ids.Add(id);
        return ids;
    }

    public struct Enumerator
    {
        private UInt128 _rest;
        public int Current { get; private set; }

        internal Enumerator(UInt128 bits) { _rest = bits; Current = -1; }

        public bool MoveNext()
        {
            if (_rest == 0) return false;
            Current = (int)UInt128.TrailingZeroCount(_rest);
            _rest &= _rest - 1;
            return true;
        }
    }
}
