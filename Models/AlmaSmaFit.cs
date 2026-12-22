namespace NumbersGoUp.Models
{
    /// <summary>
    /// For one bar: a degree-4 polynomial fitted to the 120 AlmaSMA values ending at that bar (the trend), and the three
    /// strongest cycles in what's left after removing it (Hann-windowed Fourier transform). See AlmaSmaAnalysis.
    /// The polynomial is L0·P0(t) + … + L4·P4(t) in Legendre polynomials, with t = -1 at the oldest bar and +1 at this bar.
    /// Each coefficient is one shape: L0 the average level, L1 the tilt, L2 a bowl (+) or hump (-), L3 an S-shape, L4 a
    /// W (+) or M (-) shape. Stored only in the local SQLite database.
    /// </summary>
    public class AlmaSmaFit
    {
        public long Id { get; set; }
        /// <summary>The bar this fit ends at. Deleted with it (e.g. when a split reloads the history).</summary>
        public long BarMetricId { get; set; }
        public string Symbol { get; set; }
        public DateTime BarDay { get; set; }
        public long BarDayMilliseconds { get; set; }

        public double L0 { get; set; }
        public double L1 { get; set; }
        public double L2 { get; set; }
        public double L3 { get; set; }
        public double L4 { get; set; }
        /// <summary>The polynomial's value at this bar (L0 + L1 + L2 + L3 + L4).</summary>
        public double Fitted { get; set; }
        /// <summary>Share of AlmaSMA's variation over the window the polynomial explains (1 = all of it).</summary>
        public double RSquared { get; set; }

        // The strongest cycles, strongest first; null when the remainder has fewer peaks.
        // Period: cycle length in bars. Amplitude: swing above and below the trend, in AlmaSMA units.
        // Position: where this bar is in the cycle, 0 to 1 (0 = peak, 0.25 = falling, 0.5 = trough, 0.75 = rising).
        public double? Cycle1Period { get; set; }
        public double? Cycle1Amplitude { get; set; }
        public double? Cycle1Position { get; set; }
        public double? Cycle2Period { get; set; }
        public double? Cycle2Amplitude { get; set; }
        public double? Cycle2Position { get; set; }
        public double? Cycle3Period { get; set; }
        public double? Cycle3Amplitude { get; set; }
        public double? Cycle3Position { get; set; }
    }
}
