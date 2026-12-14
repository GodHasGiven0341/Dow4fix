using System;
using System.Collections.Generic;

namespace Dow4Fix.Responsive.Trace
{
    // Append-only exact cumulative quantiles with duplicate weights. The owner holds
    // Pipeline._lk for Add, Clear and Pct. This type does not acquire a second lock.
    // Pages are retained after Clear for reuse. One AVL node per distinct value.
    internal sealed class RankSeries
    {
        const int Bits = 9, Page = 1 << Bits, Mask = Page - 1;
        struct Node
        {
            internal double Key;
            internal int Left, Right, Height, Size, Weight;
        }
        private readonly List<Node[]> pages = new List<Node[]>();
        private int root, used;
        private ref Node At(int i) => ref pages[i >> Bits][i & Mask];
        private int Size(int i) => i == 0 ? 0 : At(i).Size;
        private int Height(int i) => i == 0 ? 0 : At(i).Height;
        internal int Count => Size(root);
        internal void Clear() { root = used = 0; }
        internal void Add(double x) { root = Insert(root, x); }

        private void Repair(int i)
        {
            ref Node n = ref At(i);
            n.Height = 1 + Math.Max(Height(n.Left), Height(n.Right));
            n.Size = n.Weight + Size(n.Left) + Size(n.Right);
        }

        private int Right(int i)
        {
            ref Node n = ref At(i);
            int j = n.Left;
            n.Left = At(j).Right;
            At(j).Right = i;
            Repair(i); Repair(j);
            return j;
        }
        private int Left(int i)
        {
            ref Node n = ref At(i);
            int j = n.Right;
            n.Right = At(j).Left;
            At(j).Left = i;
            Repair(i); Repair(j);
            return j;
        }

        private int Insert(int i, double x)
        {
            if (i == 0)
            {
                int j = used + 1;
                if ((j >> Bits) == pages.Count) pages.Add(new Node[Page]);
                At(j) = new Node { Key = x, Size = 1, Weight = 1, Height = 1 };
                used = j;
                return j;
            }
            // References point into fixed-size pages even if the page list grows.
            ref Node n = ref At(i);
            int cmp = x.CompareTo(n.Key);
            if (cmp == 0) { n.Weight++; n.Size++; return i; }
            if (cmp < 0) n.Left = Insert(n.Left, x);
            else n.Right = Insert(n.Right, x);
            Repair(i);
            int balance = Height(n.Left) - Height(n.Right);
            if (balance > 1)
            {
                if (Height(At(n.Left).Left) < Height(At(n.Left).Right)) n.Left = Left(n.Left);
                return Right(i);
            }
            if (balance < -1)
            {
                if (Height(At(n.Right).Right) < Height(At(n.Right).Left)) n.Right = Right(n.Right);
                return Left(i);
            }
            return i;
        }
        internal double Pct(double p)
        {
            if (root == 0) return double.NaN;
            // Identical index to 3.2.2 PipelineRules.Pct, including midpoints to even.
            int k = Math.Max(0, Math.Min(Count - 1, (int)Math.Round(p / 100.0 * (Count - 1))));
            return AtRank(k);
        }
        internal double AtRank(int k)
        {
            int i = root;
            while (i != 0)
            {
                ref Node n = ref At(i);
                int left = Size(n.Left);
                if (k < left) i = n.Left;
                else if (k < left + n.Weight) return n.Key;
                else { k -= left + n.Weight; i = n.Right; }
            }
            throw new InvalidOperationException("Invalid rank");
        }
    }
}
