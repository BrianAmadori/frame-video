using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Reads JSON text into plain objects: a <see cref="Dictionary{TKey,TValue}"/> of string to object for each JSON object,
    /// a <see cref="List{T}"/> of object for each array, and a string, a double, a bool or null for each value.
    /// </summary>
    static class JsonText
    {
        /// <summary>
        /// Returns the value <paramref name="json"/> holds. Throws <see cref="InvalidDataException"/> when the text isn't valid JSON.
        /// </summary>
        public static object Parse(string json)
        {
            int index = 0;
            object value = ReadValue(json, ref index);

            SkipWhitespace(json, ref index);
            if (index != json.Length)
                throw Error(json, index, "text after the JSON value");

            return value;
        }

        static object ReadValue(string json, ref int index)
        {
            SkipWhitespace(json, ref index);
            if (index >= json.Length)
                throw Error(json, index, "a value");

            char character = json[index];

            if (character == '{')
                return ReadObject(json, ref index);

            if (character == '[')
                return ReadArray(json, ref index);

            if (character == '"')
                return ReadString(json, ref index);

            if (TryReadWord(json, ref index, "true"))
                return true;

            if (TryReadWord(json, ref index, "false"))
                return false;

            if (TryReadWord(json, ref index, "null"))
                return null;

            return ReadNumber(json, ref index);
        }

        static Dictionary<string, object> ReadObject(string json, ref int index)
        {
            Dictionary<string, object> members = new Dictionary<string, object>();
            index++;

            SkipWhitespace(json, ref index);
            if (index < json.Length && json[index] == '}')
            {
                index++;
                return members;
            }

            while (true)
            {
                SkipWhitespace(json, ref index);
                bool isKey = index < json.Length && json[index] == '"';
                if (!isKey)
                    throw Error(json, index, "a member name");

                string key = ReadString(json, ref index);
                Expect(json, ref index, ':');
                members[key] = ReadValue(json, ref index);

                SkipWhitespace(json, ref index);
                if (index < json.Length && json[index] == ',')
                {
                    index++;
                    continue;
                }

                Expect(json, ref index, '}');
                return members;
            }
        }

        static List<object> ReadArray(string json, ref int index)
        {
            List<object> items = new List<object>();
            index++;

            SkipWhitespace(json, ref index);
            if (index < json.Length && json[index] == ']')
            {
                index++;
                return items;
            }

            while (true)
            {
                items.Add(ReadValue(json, ref index));

                SkipWhitespace(json, ref index);
                if (index < json.Length && json[index] == ',')
                {
                    index++;
                    continue;
                }

                Expect(json, ref index, ']');
                return items;
            }
        }

        static string ReadString(string json, ref int index)
        {
            StringBuilder text = new StringBuilder();
            index++;

            while (index < json.Length)
            {
                char character = json[index++];

                if (character == '"')
                    return text.ToString();

                if (character != '\\')
                {
                    text.Append(character);
                    continue;
                }

                if (index >= json.Length)
                    break;

                char escape = json[index++];

                switch (escape)
                {
                    case 'b':
                        text.Append('\b');
                        break;
                    case 'f':
                        text.Append('\f');
                        break;
                    case 'n':
                        text.Append('\n');
                        break;
                    case 'r':
                        text.Append('\r');
                        break;
                    case 't':
                        text.Append('\t');
                        break;
                    case 'u':
                        int code = 0;
                        bool hasCode = index + 4 <= json.Length && int.TryParse(json.Substring(index, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code);
                        if (!hasCode)
                            throw Error(json, index, "four hex digits");

                        text.Append((char)code);
                        index += 4;
                        break;
                    default:
                        text.Append(escape);
                        break;
                }
            }

            throw Error(json, index, "the end of a string");
        }

        static double ReadNumber(string json, ref int index)
        {
            int start = index;

            while (index < json.Length && "+-0123456789.eE".IndexOf(json[index]) >= 0)
            {
                index++;
            }

            bool isNumber = double.TryParse(json.Substring(start, index - start), NumberStyles.Float, CultureInfo.InvariantCulture, out double number);
            if (!isNumber)
                throw Error(json, start, "a value");

            return number;
        }

        static bool TryReadWord(string json, ref int index, string word)
        {
            bool isWord = string.CompareOrdinal(json, index, word, 0, word.Length) == 0;
            if (isWord)
                index += word.Length;

            return isWord;
        }

        static void Expect(string json, ref int index, char expected)
        {
            SkipWhitespace(json, ref index);
            bool isExpected = index < json.Length && json[index] == expected;
            if (!isExpected)
                throw Error(json, index, $"'{expected}'");

            index++;
        }

        static void SkipWhitespace(string json, ref int index)
        {
            while (index < json.Length && char.IsWhiteSpace(json[index]))
            {
                index++;
            }
        }

        static InvalidDataException Error(string json, int index, string expected)
        {
            return new InvalidDataException($"Invalid JSON at character {index} of {json.Length}: expected {expected}.");
        }
    }
}
