using OWSShared;
using Xunit;

namespace OWSTests.Shared
{
    public class TextTruncationTests
    {
        private const string Emoji = "\U0001F600";

        // 50 is the chat log's name limit, 2000 its message limit.
        [Theory]
        [InlineData(50)]
        [InlineData(2000)]
        public void DropsAnEmojiThatCrossesTheLimit(int maxLength)
        {
            string letters = new string('x', maxLength - 1);

            Assert.Equal(letters, TextTruncation.Truncate(letters + Emoji + "tail", maxLength));
        }

        [Theory]
        [InlineData(50)]
        [InlineData(2000)]
        public void KeepsAnEmojiThatEndsAtTheLimit(int maxLength)
        {
            string fits = new string('x', maxLength - 2) + Emoji;

            Assert.Equal(fits, TextTruncation.Truncate(fits + "tail", maxLength));
            Assert.Equal(fits, TextTruncation.Truncate(fits, maxLength));
        }

        [Theory]
        [InlineData(null, 3, null)]
        [InlineData("", 3, "")]
        [InlineData("abc", 3, "abc")]
        [InlineData("abcd", 3, "abc")]
        [InlineData("abc", 0, "")]
        public void CutsPlainTextAtTheLimit(string value, int maxLength, string expected)
        {
            Assert.Equal(expected, TextTruncation.Truncate(value, maxLength));
        }
    }
}
