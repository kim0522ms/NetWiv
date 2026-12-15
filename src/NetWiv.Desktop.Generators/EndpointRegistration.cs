using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;

namespace NetWiv.Desktop.Generators;

public sealed partial class DesktopEndpointGenerator
{
    private static bool IsEvent(AttributeData attribute) =>
        attribute.AttributeClass?.ToDisplayString() == "NetWiv.Desktop.EventPayloadAttribute";

    private static bool IsService(IParameterSymbol parameter) => parameter.GetAttributes().Any(a =>
        a.AttributeClass?.ToDisplayString() == "NetWiv.Desktop.FromServicesAttribute");

    private static IEnumerable<IMethodSymbol> PublicEndpoints(INamespaceOrTypeSymbol owner)
    {
        foreach (var member in owner.GetMembers())
        {
            if (member is INamespaceOrTypeSymbol child && (child.IsNamespace || child.DeclaredAccessibility == Accessibility.Public))
            {
                foreach (var method in PublicEndpoints(child)) yield return method;
            }
            else if (member is IMethodSymbol { DeclaredAccessibility: Accessibility.Public } endpoint &&
                endpoint.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "NetWiv.Desktop.DesktopEndpointAttribute"))
                yield return endpoint;
        }
    }

    private sealed class Endpoint(string id, IMethodSymbol method, IParameterSymbol[] args, ITypeSymbol result,
        bool async, string kind, Codecs codec, bool named, bool scoped, bool noResult)
    {
        public string Id { get; } = id;
        public string WireId { get; set; } = "";
        public IMethodSymbol Method { get; } = method;
        public IParameterSymbol[] Args { get; } = args;
        public SortedDictionary<string, string> WireArguments { get; } = new(System.StringComparer.Ordinal);
        public string WireArgument(IParameterSymbol p) => WireArguments.TryGetValue(p.Name, out var wire) ? wire : p.Name;
        public bool Buffered { get; } = method.Parameters.Any(IsBody);
        public bool Named { get; } = named;
        public bool Scoped { get; } = scoped;
        public bool NoResult { get; } = noResult;
        public string RequestType => !Named ? Codec.Ts(Args[0].Type) : Args.Length == 0 ? "Record<string, never>" :
            "{ " + string.Join("; ", Args.Select(p => Json(p.Name) + ": " + Codec.Ts(p.Type))) + " }";
        public string RequestSchema => !Named ? Codec.Schema(Args[0].Type) :
            "{\"type\":\"object\",\"additionalProperties\":false,\"required\":[" +
            string.Join(",", Args.Select(p => Json(WireArgument(p)))) + "],\"properties\":{" +
            string.Join(",", Args.Select(p => Json(WireArgument(p)) + ":" + Codec.Schema(p.Type))) + "}}";
        public ITypeSymbol Result { get; } = result;
        public bool Async { get; } = async;
        public string Kind { get; } = kind;
        public bool Upload => Kind is "upload" or "uploadStream" or "uploadBinary";
        public bool Binary => Kind is "binary" or "uploadBinary";
        public bool Streams => Binary || Kind is "stream" or "uploadStream";
        public Codecs Codec { get; } = codec;
        public string Metadata(ITypeSymbol type) => "Contract_" + Codec.Group + ".Info_" + Codec.Index(type);
    }

    private const string Element = "global::System.Text.Json.JsonElement";
    private const string DI = "global::Microsoft.Extensions.DependencyInjection.";

    private static void EmitRegistration(StringBuilder source, List<Endpoint> models)
    {
        var scoped = models.Any(m => m.Scoped);
        if (models.Any(m => m.Named || m.NoResult))
            source.AppendLine("""
                    private static readonly global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<global::System.Text.Json.JsonElement> Json =
                        global::System.Text.Json.Serialization.Metadata.JsonMetadataServices.CreateValueInfo<global::System.Text.Json.JsonElement>(
                            new global::System.Text.Json.JsonSerializerOptions { TypeInfoResolver = global::System.Text.Json.Serialization.Metadata.JsonTypeInfoResolver.Combine() },
                            global::System.Text.Json.Serialization.Metadata.JsonMetadataServices.JsonElementConverter);
                """);
        if (models.Any(m => m.NoResult))
            source.AppendLine("    private static readonly global::System.Text.Json.JsonElement NullResult = global::System.Text.Json.JsonSerializer.Deserialize(\"null\", Json);");
        source.Append("    public static void Register(global::NetWiv.Desktop.EndpointRegistry endpoints");
        if (scoped) source.Append(", ").Append(DI).Append("IServiceScopeFactory scopes");
        source.AppendLine(")\n    {");
        if (scoped) source.AppendLine("        global::System.ArgumentNullException.ThrowIfNull(scopes);");
        foreach (var endpoint in models) EmitHandler(source, endpoint);
        source.AppendLine("    }");
    }

    private static void EmitHandler(StringBuilder source, Endpoint endpoint)
    {
        var resultType = endpoint.NoResult ? Element : Type(endpoint.Result);
        var request = endpoint.Named ? Element : Type(endpoint.Args[0].Type);
        var streamingScope = endpoint.Scoped && endpoint.Streams;
        var awaitable = endpoint.Async || (endpoint.Scoped && !streamingScope);
        source.Append("        endpoints.").Append(endpoint.Kind switch
        {
            "stream" => "AddStream", "binary" => "AddBinary",
            "upload" => endpoint.Buffered ? "AddBody" : "AddUpload",
            "uploadStream" => endpoint.Buffered ? "AddBodyStream" : "AddUploadStream",
            "uploadBinary" => endpoint.Buffered ? "AddBodyBinary" : "AddUploadBinary", _ => "Add"
        }).Append('<').Append(request);
        if (!endpoint.Binary) source.Append(", ").Append(resultType);
        source.Append(">(").Append(Literal(endpoint.WireId)).Append(", ").Append(endpoint.Named ? "Json" : endpoint.Metadata(endpoint.Args[0].Type));
        if (!endpoint.Binary) source.Append(", ").Append(endpoint.NoResult ? "Json" : endpoint.Metadata(endpoint.Result));
        source.Append(endpoint.Scoped ? ", " : ", static ").Append(awaitable ? "async " : "")
            .AppendLine(endpoint.Upload ? "(args, body, context, cancellation) =>" : "(args, context, cancellation) =>")
            .AppendLine("        {");
        if (endpoint.Named)
        {
            source.AppendLine("            if (args.ValueKind != global::System.Text.Json.JsonValueKind.Object) throw new global::System.Text.Json.JsonException(\"Expected named arguments.\");")
                .AppendLine("            int count = 0;\n            foreach (var property in args.EnumerateObject()) count++;")
                .Append("            if (count != ").Append(endpoint.Args.Length);
            foreach (var p in endpoint.Args)
                source.Append(" || !args.TryGetProperty(").Append(Literal(endpoint.WireArgument(p))).Append(", out var arg").Append(p.Ordinal).Append(")");
            source.AppendLine(") throw new global::System.Text.Json.JsonException(\"Missing, duplicate or unknown argument.\");");
            foreach (var p in endpoint.Args)
                source.Append("            var value").Append(p.Ordinal).Append(" = global::System.Text.Json.JsonSerializer.Deserialize(arg")
                    .Append(p.Ordinal).Append(", ").Append(endpoint.Metadata(p.Type)).AppendLine(")!;");
        }
        if (streamingScope)
            source.Append("            var scope = context.RetainResponseScope(").Append(DI).AppendLine("ServiceProviderServiceExtensions.CreateAsyncScope(scopes));");
        else if (endpoint.Scoped)
            source.Append("            await using var scope = ").Append(DI).AppendLine("ServiceProviderServiceExtensions.CreateAsyncScope(scopes);");
        static string Resolve(ITypeSymbol type) => DI + "ServiceProviderServiceExtensions.GetRequiredService<" +
            Type(type.WithNullableAnnotation(NullableAnnotation.NotAnnotated)) + ">(scope.ServiceProvider)";
        string Argument(IParameterSymbol parameter) => IsService(parameter) ? Resolve(parameter.Type) :
            Name(parameter.Type) == "NetWiv.Desktop.EndpointContext" ? "context" :
            Name(parameter.Type) == "System.Threading.CancellationToken" ? "cancellation" :
            IsBody(parameter) || Name(parameter.Type) == "System.IO.Stream" ? "body" :
            endpoint.Named ? "value" + parameter.Ordinal : "args";
        var method = endpoint.Method;
        var target = method.IsStatic ? Type(method.ContainingType) : Resolve(method.ContainingType);
        var invocation = target + ".@" + method.Name + "(" + string.Join(", ", method.Parameters.Select(Argument)) + ")";
        if (endpoint.Async) invocation = "await " + invocation + ".ConfigureAwait(false)";
        if (endpoint.NoResult)
        {
            source.Append("            ").Append(invocation).AppendLine(";");
            invocation = "NullResult";
        }
        if (!awaitable && endpoint.Kind is not ("stream" or "uploadStream"))
            invocation = "new global::System.Threading.Tasks.ValueTask<" + resultType + ">(" + invocation + ")";
        source.Append("            return ").Append(invocation).AppendLine(";\n        });");
    }
}
