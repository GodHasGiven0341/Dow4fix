using System;
using System.Globalization;
namespace Dow4Fix.Responsive.Trace
{
    // For the pipeline's human-readable 0.# ms summaries ONLY.
    // Protect with the existing Pipeline._lk. Never use for playback, CSV or control.
    internal sealed class AstraDisplaySeries
    {
        // A 10 ms block holds 100 tenths. Allocate only blocks that receive a sample.
        private readonly int[][] bins = new int[501][];
        private readonly int[] totals = new int[501];
        private readonly RankSeries low = new RankSeries(), high = new RankSeries();
        internal int Count { get; private set; }
        internal void Clear()
        {
            for(int g=0;g<bins.Length;g++) if(totals[g]!=0)
            {
                Array.Clear(bins[g],0,100);
                totals[g]=0;
            }
            low.Clear(); high.Clear(); Count=0;
        }
        internal void Add(double x)
        {
            if (!(x >= 0)) low.Add(x); // Includes NaN (sorts first).
            else if (x > 5000) high.Add(x);
            else
            {
                double shifted=x*10.0+0.5;
                int unit=(int)shifted;
                // Let the exact target runtime formatter decide decimal half cases,
                // including values just to either side of a decimal midpoint.
                if(Math.Abs(shifted-Math.Round(shifted))<1e-8)
                    unit=(int)Math.Round(10*double.Parse(PipelineRules.Fmt(x),CultureInfo.InvariantCulture));
                int g=unit/100;
                if(bins[g]==null)bins[g]=new int[100];
                bins[g][unit%100]++;
                totals[g]++;
            }
            Count++;
        }
        internal double Pct(double p)
        {
            if(Count==0)return double.NaN;
            int k=Math.Max(0,Math.Min(Count-1,(int)Math.Round(p/100.0*(Count-1))));
            if(k<low.Count)return low.AtRank(k);
            if(k>=Count-high.Count)return high.AtRank(k-Count+high.Count);
            k-=low.Count;
            for(int i=0;i<totals.Length;i++)
            {
                if(k>=totals[i]){k-=totals[i];continue;}
                for(int j=0;j<100;j++)
                {
                    k-=bins[i][j];
                    if(k<0)return (100*i+j)/10.0;
                }
            }
            throw new InvalidOperationException("Invalid display rank");
        }
    }
}
