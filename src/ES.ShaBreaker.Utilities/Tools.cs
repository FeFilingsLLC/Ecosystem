using System;
using System.Collections.Generic;
using System.Text;

namespace ES.ShaBreaker.Utilities
{
    public static class Tools
    {

        public static void FeedAndNormalize(double[] A, double[] B, double[] dest, double[] addage, uint colCount, uint rowCount)
        {
            for (uint col = 0; col < colCount; col++)
            {
                double norm = 0.0;
                for (uint row = 0; row < rowCount; row++)
                {
                    double sum = 0.0;

                    for (uint subIndex = 0; subIndex < colCount; subIndex++)
                        sum += A[row * colCount + subIndex] * B[(subIndex * colCount) + col] + addage[(subIndex * colCount) + col];

                    dest[rowCount * colCount + col] = Math.Abs(sum);
                    norm += dest[rowCount * colCount + col];
                }

                if (norm != 0.0)
                    for (uint row = 0; row < rowCount; row++)
                        dest[row * colCount + col] /= norm;
            }
        }
    }
}
