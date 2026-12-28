using System.Buffers.Binary;
using InfiniteGPU.LiteRTTests;
using InfiniteGPU.Runtime.LiteRT;

if (args is not ([] or ["--schema", _, _, _] or ["--native"] or ["--calibration"]))
{
    Console.Error.WriteLine("Expected --native, --calibration or --schema <flatc> <schema.fbs> <output>.");
    return 2;
}

var fixtures = Fixture.All().ToArray();
foreach (var fixture in fixtures)
{
    var model = LiteModel.Compile(fixture.Region, default);
    if (model.Length < 16 || BinaryPrimitives.ReadUInt32LittleEndian(model) >= model.Length ||
        !model.AsSpan(4, 4).SequenceEqual("TFL3"u8) ||
        !model.AsSpan().SequenceEqual(LiteModel.Compile(fixture.Region, default)))
        throw new InvalidDataException($"Invalid or nondeterministic FlatBuffer for {fixture.Name}.");
    if (args is ["--schema", var compiler, var schema, var output])
        SchemaChecks.Verify(compiler, schema, output, fixture, model);
}
Fixture.RejectUnsupported();
try
{
    LiteModel.Compile(fixtures[0].Region, new CancellationToken(canceled: true));
    throw new InvalidDataException("A cancelled conversion ran.");
}
catch (OperationCanceledException) { }
int kinds = fixtures.SelectMany(f => f.Region.Steps).Select(s => s.Operation.Kind).Distinct().Count();
Console.WriteLine($"PASS {fixtures.Length} deterministic TFL3 models, {kinds} distinct operations, unsupported layouts, attributes and cancellation.");
if (args is ["--native"]) NativeChecks.Verify(fixtures);
if (args is ["--calibration"]) NativeChecks.Calibrate(fixtures[0]);
return 0;
