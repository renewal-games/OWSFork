namespace OWSShared
{
    /// <summary>
    /// Shortens text to a number of UTF-16 chars without splitting a surrogate pair. Half a pair has no UTF-8 encoding,
    /// so Npgsql throws when it binds one and the whole statement is lost.
    /// </summary>
    public static class TextTruncation
    {
        /// <summary>
        /// The first <paramref name="maxLength"/> chars of <paramref name="value"/>, or one fewer when the cut would land
        /// inside a surrogate pair. Null and short values come back unchanged.
        /// </summary>
        public static string Truncate(string value, int maxLength)
        {
            if (value == null || value.Length <= maxLength)
            {
                return value;
            }

            int keep = maxLength > 0 && char.IsHighSurrogate(value[maxLength - 1]) ? maxLength - 1 : maxLength;
            return value.Substring(0, keep);
        }
    }
}
