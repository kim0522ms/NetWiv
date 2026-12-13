using System.Linq;
using Microsoft.CodeAnalysis;

namespace NetWiv.Desktop.Generators;

public sealed partial class DesktopEndpointGenerator
{
    private static bool IsWireConverter(AttributeData attribute) =>
        attribute.AttributeClass?.ToDisplayString() == "NetWiv.Desktop.DesktopWireConverterAttribute";

    private sealed partial class Codecs
    {
        private string? BindConverter(WireType model)
        {
            if (Policy.Preset is not null) return "wire converters require the independent codec";
            var arguments = model.Symbol.GetAttributes().First(IsWireConverter).ConstructorArguments;
            if (arguments.Length != 2 || arguments[0].Value is not ITypeSymbol wire ||
                arguments[1].Value is not INamedTypeSymbol converter || converter.IsUnboundGenericType || !Accessible(converter))
                return "declare a wire type and an accessible converter type";
            if (wire.GetAttributes().Any(IsWireConverter) || SymbolEqualityComparer.Default.Equals(wire, model.Symbol))
                return "a converter must map directly to a JSON wire type";
            bool Matches(string name, ITypeSymbol input, ITypeSymbol result) =>
                converter.GetMembers(name).OfType<IMethodSymbol>().Any(method =>
                    method.IsStatic && !method.IsGenericMethod && Accessible(method) && method.Parameters.Length == 1 &&
                    method.Parameters[0].RefKind == RefKind.None && SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, input) &&
                    SymbolEqualityComparer.Default.Equals(method.ReturnType, result));
            if (!Matches("FromWire", wire, model.Symbol) || !Matches("ToWire", model.Symbol, wire))
                return "wire converters need accessible static FromWire(wire) and ToWire(value) methods with matching result types";
            model.Element = wire;
            model.Converter = converter;
            return null;
        }
    }
}
