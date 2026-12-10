using System.Text;

namespace Shoggoth.Host;

/// <summary>
/// Читаемый показ аргументов tool-вызовов (паттерн QP: MessageViewModel.
/// FormatToolCall / UnescapeJsonForDisplay, QwenPlayground.App/ViewModels/
/// MessageViewModel.cs:25-91).
///
/// Сырой JSON аргументов в чате — эскейп-каша: «\n» вместо переносов строк,
/// «\u041F» вместо кириллицы. Single-pass unescape значений JSON-строк:
/// \n → перенос, \t → таб и т.д. Состояние in/out-of-string отслеживается,
/// поэтому литеральный «\\n» (два символа: бэкшлэш + n) переносом НЕ становится.
/// </summary>
public static class ToolCallText
{
    public static string UnescapeForDisplay(string json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return json;
        }

        var sb = new StringBuilder(json.Length);
        var inString = false;

        for (var i = 0; i < json.Length; i++)
        {
            var c = json[i];

            if (inString)
            {
                if (c == '\\' && i + 1 < json.Length)
                {
                    var next = json[++i];
                    switch (next)
                    {
                        case 'n': sb.Append('\n'); break;
                        case 't': sb.Append('\t'); break;
                        case 'r': sb.Append('\r'); break;
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'u':
                            if (i + 4 < json.Length
                                && ushort.TryParse(json.AsSpan(i + 1, 4), System.Globalization.NumberStyles.HexNumber,
                                    System.Globalization.CultureInfo.InvariantCulture, out var code))
                            {
                                sb.Append((char)code);
                                i += 4;
                            }
                            else
                            {
                                // Битая \u-последовательность — оставляем как есть, хвост читается дословно.
                                sb.Append('\\').Append('u');
                            }

                            break;
                        default: sb.Append('\\').Append(next); break;
                    }
                }
                else if (c == '"')
                {
                    inString = false;
                    sb.Append(c);
                }
                else
                {
                    sb.Append(c);
                }
            }
            else
            {
                if (c == '"')
                {
                    inString = true;
                }

                sb.Append(c);
            }
        }

        return sb.ToString();
    }
}
