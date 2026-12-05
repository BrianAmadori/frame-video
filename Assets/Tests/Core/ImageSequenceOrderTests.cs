using System.Collections.Generic;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class ImageSequenceOrderTests
    {
        [Test]
        public void Sort_OrdersNumbersInFileNamesByValue()
        {
            List<string> files = new List<string> { "f_10.png", "f_9.png", "f_100.png" };

            ImageSequenceOrder.Sort(files);

            CollectionAssert.AreEqual(new[] { "f_9.png", "f_10.png", "f_100.png" }, files);
        }
    }
}
