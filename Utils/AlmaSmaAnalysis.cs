namespace NumbersGoUp.Utils
{
    /// <summary>A strong cycle in what's left of AlmaSMA after the trend is removed.</summary>
    /// <param name="PeriodDays">Cycle length in bars (trading days).</param>
    /// <param name="Amplitude">Size of the swing above and below the trend, in AlmaSMA units.</param>
    /// <param name="Position">Where the newest bar is in the cycle, 0 to 1: 0 = peak, 0.25 = falling, 0.5 = trough, 0.75 = rising.</param>
    public record Cycle(double PeriodDays, double Amplitude, double Position);

    /// <param name="Coefficients">
    /// L0..L4 of L0·P0(t) + L1·P1(t) + L2·P2(t) + L3·P3(t) + L4·P4(t), the Legendre polynomials, with t from -1 (oldest bar)
    /// to +1 (newest bar). L0 is the average level, L1 the tilt, L2 the bowl or hump, L3 the S-shape, L4 the W or M shape.
    /// </param>
    /// <param name="Fitted">The polynomial's value at the newest bar (the sum of the coefficients, since every Pk(1) = 1).</param>
    /// <param name="RSquared">Share of AlmaSMA's variation the polynomial explains (1 = all of it).</param>
    /// <param name="Residuals">AlmaSMA minus the polynomial, oldest first.</param>
    public record PolynomialFit(double[] Coefficients, double Fitted, double RSquared, double[] Residuals);

    /// <summary>
    /// Fits a degree-4 polynomial to a window of 120 AlmaSMA values (the trend), written in the Legendre basis so each
    /// coefficient describes one shape and doesn't depend on the others, then finds the strongest cycles in what's left
    /// with a Hann-windowed Fourier transform.
    /// </summary>
    public static class AlmaSmaAnalysis
    {
        public const int WINDOW = 120;
        public const int DEGREE = 4;
        public const int CYCLES = 3;

        /// <summary>t for each point: -1 for the oldest, +1 for the newest (where the Legendre polynomials are defined).</summary>
        private static readonly double[] T = Enumerable.Range(0, WINDOW).Select(i => 2.0 * i / (WINDOW - 1) - 1).ToArray();

        /// <summary>The least-squares solution as a matrix: coefficients = Projection · values. The same for every window.</summary>
        private static readonly double[,] Projection = BuildProjection();

        private static readonly double[] Hann = Enumerable.Range(0, WINDOW).Select(i => 0.5 * (1 - Math.Cos(2 * Math.PI * i / (WINDOW - 1)))).ToArray();
        private static readonly double HannSum = Hann.Sum();

        /// <summary>Fits the polynomial to <paramref name="valuesAsc"/>: exactly <see cref="WINDOW"/> values, oldest first.</summary>
        public static PolynomialFit Fit(IReadOnlyList<double> valuesAsc)
        {
            if (valuesAsc.Count != WINDOW) { throw new ArgumentException($"Expected {WINDOW} values, got {valuesAsc.Count}", nameof(valuesAsc)); }
            var coefficients = new double[DEGREE + 1];
            for (var k = 0; k <= DEGREE; k++)
            {
                double sum = 0;
                for (var i = 0; i < WINDOW; i++) { sum += Projection[k, i] * valuesAsc[i]; }
                coefficients[k] = sum;
            }
            var residuals = new double[WINDOW];
            double mean = valuesAsc.Average(), residualSquares = 0, totalSquares = 0;
            for (var i = 0; i < WINDOW; i++)
            {
                residuals[i] = valuesAsc[i] - Evaluate(coefficients, T[i]);
                residualSquares += residuals[i] * residuals[i];
                totalSquares += (valuesAsc[i] - mean) * (valuesAsc[i] - mean);
            }
            // A flat series is fitted exactly.
            var rSquared = totalSquares < 1e-12 ? 1 : 1 - residualSquares / totalSquares;
            return new PolynomialFit(coefficients, coefficients.Sum(), rSquared, residuals);
        }

        /// <summary>The polynomial with the given Legendre coefficients at t (-1 = oldest bar, +1 = newest).</summary>
        public static double Evaluate(IReadOnlyList<double> coefficients, double t)
        {
            double result = 0;
            for (var k = 0; k < coefficients.Count; k++) { result += coefficients[k] * Legendre(k, t); }
            return result;
        }

        /// <summary>The Legendre polynomial Pk(t), by the recurrence (k+1)·Pk+1 = (2k+1)·t·Pk - k·Pk-1.</summary>
        public static double Legendre(int k, double t)
        {
            if (k == 0) { return 1; }
            double previous = 1, current = t;
            for (var n = 1; n < k; n++) { (previous, current) = (current, ((2 * n + 1) * t * current - n * previous) / (n + 1)); }
            return current;
        }

        /// <summary>
        /// The strongest cycles in <paramref name="residualsAsc"/>, strongest first: peaks of the Hann-windowed spectrum, so
        /// one cycle isn't reported twice from neighbouring frequencies. Periods run from 2 bars to the window length.
        /// </summary>
        public static IReadOnlyList<Cycle> Cycles(IReadOnlyList<double> residualsAsc, int count = CYCLES)
        {
            var half = WINDOW / 2;
            // Peaks are found on the raw spectrum; the amplitude correction (×2 except at period 2) would otherwise
            // make leakage next to a period-2 cycle look stronger than the cycle itself.
            var (magnitudeK, amplitude, phase) = Transform(residualsAsc);
            var magnitude = new double[half + 2];
            Array.Copy(magnitudeK, magnitude, half + 1);
            var peaks = new List<Cycle>();
            for (var k = 1; k <= half; k++)
            {
                if (amplitude[k] < 1e-9 || magnitude[k] <= magnitude[k - 1] || magnitude[k] < magnitude[k + 1]) { continue; }
                // The component is A·cos(2πk·i/N + φ); its angle at the newest bar, as a share of a cycle.
                var angle = 2 * Math.PI * k * (WINDOW - 1) / WINDOW + phase[k];
                var position = ((angle / (2 * Math.PI)) % 1 + 1) % 1;
                peaks.Add(new Cycle((double)WINDOW / k, amplitude[k], position));
            }
            return peaks.OrderByDescending(p => p.Amplitude).Take(count).ToList();
        }

        /// <summary>
        /// The full spectrum of <paramref name="residualsAsc"/>: the amplitude (same units and scaling as <see cref="Cycle.Amplitude"/>)
        /// at every cycle length the window can resolve, longest first: 120, 60, 40, 30, … 2 bars.
        /// </summary>
        public static IReadOnlyList<(double PeriodDays, double Amplitude)> Spectrum(IReadOnlyList<double> residualsAsc)
        {
            var (_, amplitude, _) = Transform(residualsAsc);
            return Enumerable.Range(1, WINDOW / 2).Select(k => ((double)WINDOW / k, amplitude[k])).ToList();
        }

        /// <summary>Hann-windowed discrete Fourier transform for k = 1..N/2 (index 0 unused): raw magnitude, amplitude and phase.</summary>
        private static (double[] Magnitude, double[] Amplitude, double[] Phase) Transform(IReadOnlyList<double> residualsAsc)
        {
            if (residualsAsc.Count != WINDOW) { throw new ArgumentException($"Expected {WINDOW} values, got {residualsAsc.Count}", nameof(residualsAsc)); }
            var half = WINDOW / 2;
            var magnitude = new double[half + 1];
            var amplitude = new double[half + 1];
            var phase = new double[half + 1];
            for (var k = 1; k <= half; k++)
            {
                double re = 0, im = 0;
                for (var i = 0; i < WINDOW; i++)
                {
                    var angle = 2 * Math.PI * k * i / WINDOW;
                    var v = residualsAsc[i] * Hann[i];
                    re += v * Math.Cos(angle);
                    im -= v * Math.Sin(angle);
                }
                magnitude[k] = Math.Sqrt(re * re + im * im);
                // The Nyquist bin (period 2) has no paired negative frequency.
                amplitude[k] = (k == half ? 1 : 2) * magnitude[k] / HannSum;
                phase[k] = Math.Atan2(im, re);
            }
            return (magnitude, amplitude, phase);
        }

        /// <summary>(VᵀV)⁻¹Vᵀ for the matrix V of Legendre polynomials at each point, via a QR decomposition (Gram-Schmidt, twice for accuracy).</summary>
        private static double[,] BuildProjection()
        {
            int n = WINDOW, m = DEGREE + 1;
            var q = new double[m][];
            var r = new double[m, m];
            for (var j = 0; j < m; j++)
            {
                var column = T.Select(t => Legendre(j, t)).ToArray();
                for (var pass = 0; pass < 2; pass++)
                {
                    for (var p = 0; p < j; p++)
                    {
                        var dot = 0.0;
                        for (var i = 0; i < n; i++) { dot += q[p][i] * column[i]; }
                        r[p, j] += dot;
                        for (var i = 0; i < n; i++) { column[i] -= dot * q[p][i]; }
                    }
                }
                var norm = Math.Sqrt(column.Sum(v => v * v));
                r[j, j] = norm;
                q[j] = column.Select(v => v / norm).ToArray();
            }
            // Solve R·P = Qᵀ by back substitution.
            var projection = new double[m, n];
            for (var i = 0; i < n; i++)
            {
                for (var row = m - 1; row >= 0; row--)
                {
                    var value = q[row][i];
                    for (var c = row + 1; c < m; c++) { value -= r[row, c] * projection[c, i]; }
                    projection[row, i] = value / r[row, row];
                }
            }
            return projection;
        }
    }
}
