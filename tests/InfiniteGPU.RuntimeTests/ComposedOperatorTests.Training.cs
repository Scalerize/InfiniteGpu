using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.RuntimeTests;

public sealed partial class ComposedOperatorTests
{
    private static IEnumerable<Example> Updates(LibrarySchema schema)
    {
        const double alpha = .5, beta = .75, epsilon = .25, decay = .0625, norm = .125, rate = .25;
        foreach (long step in new[] { 0L, 3L })
        {
            var model = Model(schema);
            var graph = model.Graph;
            var update = graph.Node.Single();
            var data = new List<byte[]>();
            void Input(string name, byte[] input, int type = 1, params long[] shape)
            {
                data.Add(input);
                graph.Input.Add(Port(name, type, shape));
                update.Input.Add(name);
            }
            void Output(string name)
            {
                update.Output.Add(name);
                graph.Output.Add(Port(name, 1, 2));
            }

            Input("rate", Floats((float)rate));
            Input("step", Longs(step), 7);
            Input("x", Floats(-1, 2), 1, 2);
            Input("g", Floats(.25f, -.75f), 1, 2);
            Output("parameter");
            update.Attribute.Add(Real("norm_coefficient", (float)norm));
            if (schema.Name != "Adagrad")
            {
                Input("velocity", Floats(.5f, -.25f), 1, 2);
                Output("next_velocity");
                update.Attribute.Add(Real("alpha", (float)alpha));
                update.Attribute.Add(Real("beta", (float)beta));
            }
            if (schema.Name == "Momentum") update.Attribute.Add(Text("mode", "nesterov"));
            else
            {
                Input("history", Floats(.75f, .5f), 1, 2);
                Output("next_history");
                update.Attribute.Add(Real("epsilon", (float)epsilon));
                if (schema.Name == "Adagrad") update.Attribute.Add(Real("decay_factor", (float)decay));
            }

            // Independent, scalar double-precision reference, including step zero.
            var result = new List<byte[]>();
            var weights = new float[2];
            var velocity = new float[2];
            var history = new float[2];
            for (int i = 0; i < 2; ++i)
            {
                double x = i == 0 ? -1 : 2;
                double gradient = (i == 0 ? .25 : -.75) + norm * x;
                double v = i == 0 ? .5 : -.25;
                double h = i == 0 ? .75 : .5;
                switch (schema.Name)
                {
                    case "Adagrad":
                        h += gradient * gradient;
                        x -= rate / (1 + decay * step) * gradient / (Math.Sqrt(h) + epsilon);
                        break;
                    case "Momentum":
                        v = alpha * v + (step > 0 ? beta : 1) * gradient;
                        x -= rate * (gradient + alpha * v);
                        break;
                    case "Adam":
                        h = beta * h + (1 - beta) * gradient * gradient;
                        v = alpha * v + (1 - alpha) * gradient;
                        double correction = step == 0 ? 1 :
                            Math.Sqrt(1 - Math.Pow(beta, step)) / (1 - Math.Pow(alpha, step));
                        x -= rate * correction * v / (Math.Sqrt(h) + epsilon);
                        break;
                    default: throw new InvalidDataException(schema.Name);
                }
                weights[i] = (float)x;
                velocity[i] = (float)v;
                history[i] = (float)h;
            }
            result.Add(Floats(weights));
            if (schema.Name != "Adagrad") result.Add(Floats(velocity));
            if (schema.Name != "Momentum") result.Add(Floats(history));
            yield return new(model, [.. data], [.. result]);
        }
    }
}
