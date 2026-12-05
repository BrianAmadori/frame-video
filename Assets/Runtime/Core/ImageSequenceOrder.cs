using System.Collections.Generic;
using System.IO;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Orders the files of an image sequence the way a person reads their names: numbers compare by value,
    /// so <c>Ember_9</c> comes before <c>Ember_10</c>, which comes before <c>Ember_100</c>.
    /// </summary>
    public static class ImageSequenceOrder
    {
        /// <summary>
        /// Sorts file paths by their file names, in natural order.
        /// </summary>
        public static void Sort(List<string> paths)
        {
            paths.Sort(Compare);
        }

        /// <summary>
        /// Compares the file names of two paths in natural order. Letters compare without case.
        /// </summary>
        public static int Compare(string pathA, string pathB)
        {
            string nameA = Path.GetFileName(pathA);
            string nameB = Path.GetFileName(pathB);
            int indexA = 0;
            int indexB = 0;

            while (indexA < nameA.Length && indexB < nameB.Length)
            {
                bool areBothDigits = char.IsDigit(nameA[indexA]) && char.IsDigit(nameB[indexB]);
                int order;

                if (areBothDigits)
                {
                    order = CompareNumbers(nameA, ref indexA, nameB, ref indexB);
                }
                else
                {
                    order = char.ToUpperInvariant(nameA[indexA]).CompareTo(char.ToUpperInvariant(nameB[indexB]));
                    indexA++;
                    indexB++;
                }

                if (order != 0)
                    return order;
            }

            int lengthOrder = (nameA.Length - indexA).CompareTo(nameB.Length - indexB);
            if (lengthOrder != 0)
                return lengthOrder;

            return string.CompareOrdinal(nameA, nameB);
        }

        static int CompareNumbers(string nameA, ref int indexA, string nameB, ref int indexB)
        {
            int startA = SkipZeros(nameA, indexA);
            int startB = SkipZeros(nameB, indexB);
            int endA = SkipDigits(nameA, startA);
            int endB = SkipDigits(nameB, startB);

            int order = (endA - startA).CompareTo(endB - startB);
            if (order == 0)
                order = string.CompareOrdinal(nameA, startA, nameB, startB, endA - startA);

            indexA = endA;
            indexB = endB;
            return order;
        }

        static int SkipZeros(string name, int index)
        {
            while (index < name.Length - 1 && name[index] == '0' && char.IsDigit(name[index + 1]))
            {
                index++;
            }

            return index;
        }

        static int SkipDigits(string name, int index)
        {
            while (index < name.Length && char.IsDigit(name[index]))
            {
                index++;
            }

            return index;
        }
    }
}
