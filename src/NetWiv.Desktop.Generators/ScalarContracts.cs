using System.Text;

namespace NetWiv.Desktop.Generators;

public sealed partial class DesktopEndpointGenerator
{
    private sealed partial class Codecs
    {
        private static void EmitScalarRead(StringBuilder source, string kind)
        {
            source.AppendLine("        if (value.ValueKind != global::System.Text.Json.JsonValueKind.String) throw new global::System.Text.Json.JsonException(\"Expected a scalar string.\");\n        var text = value.GetString()!;");
            if (kind == "Uri")
                source.AppendLine("        if (!global::System.Uri.TryCreate(text, global::System.UriKind.RelativeOrAbsolute, out var result)) throw new global::System.Text.Json.JsonException(\"Invalid URI string.\");");
            else
            {
                var format = kind == "DateOnly" ? "\"yyyy-MM-dd\"" : kind == "TimeOnly" ? "new[] { \"HH:mm:ss\", \"HH:mm:ss.FFFFFFF\" }" : "\"c\"";
                source.Append("        if (!global::System.").Append(kind).Append(".TryParseExact(text, ").Append(format)
                    .Append(", global::System.Globalization.CultureInfo.InvariantCulture, global::System.Globalization.").Append(kind == "TimeSpan" ? "TimeSpanStyles" : "DateTimeStyles")
                    .AppendLine(".None, out var result)) throw new global::System.Text.Json.JsonException(\"Invalid invariant scalar string.\");");
            }
            source.AppendLine("        return result;");
        }

        private static void EmitScalarWrite(StringBuilder source, string kind)
        {
            if (kind == "Uri") source.AppendLine("        writer.WriteStringValue(value.OriginalString);");
            else
            {
                var format = kind == "DateOnly" ? "yyyy-MM-dd" : kind == "TimeOnly" ? "HH:mm:ss.FFFFFFF" : "c";
                source.Append("        writer.WriteStringValue(value.ToString(").Append(Literal(format))
                    .AppendLine(", global::System.Globalization.CultureInfo.InvariantCulture));");
            }
        }
    }
}
