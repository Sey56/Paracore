using System.Globalization;

namespace CoreScript.Engine.Globals
{
    /// <summary>
    /// A number that REMEMBERS the unit it was converted to.
    /// <para>
    /// ⚠⚠ WHY THIS EXISTS (2026-12-15). A table column is only honest if its header names the
    /// unit of the cells under it. A projection such as
    /// <c>.Select(rm =&gt; new { rm.Id, Area = rm.GetNum("Area", "m2", 3) })</c> produces a plain
    /// <c>double</c> — the unit the caller asked GetNum for is gone by the time <c>.Table()</c>
    /// sees the row, so the engine could only print a bare <c>Area</c> header and a reader had
    /// to guess whether 3.406 was m² or ft².
    /// </para>
    /// <para>
    /// Every unit-taking accessor (<c>GetNum</c>, <c>GetVal</c>, <c>GetStr</c> with a unit)
    /// therefore returns this value instead of a bare <c>double</c>/<c>string</c> whenever it
    /// converts: it converts implicitly to its underlying value, so arithmetic, comparisons and
    /// anonymous-type properties all still compile and behave as before — and it carries the
    /// unit token along. <see cref="TableColumnUnits"/> reads those tokens off the rows a table
    /// is built from and labels the headers (<c>Area (m²)</c>).
    /// </para>
    /// </summary>
    public readonly struct UnitValue : IEquatable<UnitValue>, IFormattable, IComparable<UnitValue>
    {
        private readonly double _value;
        private readonly string? _unit;

        public UnitValue(double value, string? unit)
        {
            _value = value;
            _unit = unit;
        }

        /// <summary>The number, already converted to <see cref="Unit"/>.</summary>
        public double Value => _value;

        /// <summary>The unit token the value was converted to ("m2", "ft", …); null when none applied.</summary>
        public string? Unit => _unit;

        public static implicit operator double(UnitValue v) => v._value;
        public static implicit operator UnitValue(double value) => new UnitValue(value, null);

        public bool Equals(UnitValue other) => _value.Equals(other._value) && string.Equals(_unit, other._unit, System.StringComparison.Ordinal);
        public override bool Equals(object? obj) => obj is UnitValue other && Equals(other);
        public override int GetHashCode() => System.HashCode.Combine(_value, _unit);
        public int CompareTo(UnitValue other) => _value.CompareTo(other._value);

        public static bool operator ==(UnitValue a, UnitValue b) => a.Equals(b);
        public static bool operator !=(UnitValue a, UnitValue b) => !a.Equals(b);

        public override string ToString() => _value.ToString(CultureInfo.InvariantCulture);
        public string ToString(string? format, IFormatProvider? formatProvider) => _value.ToString(format, formatProvider ?? CultureInfo.InvariantCulture);
        public string ToString(string? format) => _value.ToString(format, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// A text value that REMEMBERS the unit it was rendered in — the <c>GetVal(name, unit,
    /// decimals)</c> / <c>GetStr(name, unit, decimals)</c> twin of <see cref="UnitValue"/>.
    /// Implicitly a <c>string</c>, so it drops into projections unchanged.
    /// </summary>
    public readonly struct UnitText : IEquatable<UnitText>
    {
        private readonly string _text;
        private readonly string? _unit;

        public UnitText(string text, string? unit)
        {
            _text = text ?? "";
            _unit = unit;
        }

        public string Text => _text;
        public string? Unit => _unit;

        public static implicit operator string(UnitText v) => v._text ?? "";
        public static implicit operator UnitText(string text) => new UnitText(text, null);

        public bool Equals(UnitText other) => string.Equals(_text, other._text, System.StringComparison.Ordinal) && string.Equals(_unit, other._unit, System.StringComparison.Ordinal);
        public override bool Equals(object? obj) => obj is UnitText other && Equals(other);
        public override int GetHashCode() => System.HashCode.Combine(_text, _unit);
        public override string ToString() => _text ?? "";
    }
}
