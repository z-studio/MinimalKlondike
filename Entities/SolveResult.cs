using System;

namespace Klondike.Entities {
    public enum ESolveResult {
        Unknown,
        Impossible,
        Solved,
        Minimal
    }

    public struct SolveDetail {
        public ESolveResult Result;
        public int States;
        public TimeSpan Time;
        public int Moves;

        /// <summary>
        /// 在最终保留的走法序列上，七列牌桌首次不再有任何盖牌（隐牌）时，当时的 <see cref="Board.MovesMade"/> 累计步数；
        /// 若该局路径上从未达成（含无解或未重放到解）则为 0。
        /// </summary>
        public int MovesMadeWhenAllTableauHiddenRevealed;

        public override string ToString() {
            return $"{Result} ({States})";
        }
    }
}