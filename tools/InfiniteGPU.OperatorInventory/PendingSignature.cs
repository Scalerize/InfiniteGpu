using System.Text;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;

/// <summary>Planning hints for unbound contracts. These labels are never used by admission or dispatch.</summary>
internal sealed record PendingSignature(OperationContract Contract, string Cpu, string DirectMl, string ExtendedCpu)
{
    private const string Platform = "Plateforme explicite";
    private const string Structure = "Structure ou contrôle";
    private const string Effect = "État ou génération aléatoire";
    private const string Kernel = "Noyau spécialisé";
    private const string Composition = "Composition à étudier";
    private const string Mutation = "Écriture à isoler";
    private const string Alias = "Vue ou alias";
    private const string Obsolete = "Version obsolète";
    private const string Language = "Langage et objets";
    private const string Sampling = "Échantillonnage et bruit";
    private const string Quantization = "Quantification";
    private const string Sparse = "Tenseurs creux et irréguliers";
    private const string Signal = "Signal et nombres complexes";
    private const string ClassicalMl = "ONNX ML et données tabulaires";
    private LibrarySchema Schema => Contract.Schema!;

    private (string Command, string Requirement) Resource()
    {
        if (AtenOperations.ResourceCommand(Schema) is { } command)
            return (command.ToString(), command switch
            {
                AcceleratorResource.CudaTransfer or AcceleratorResource.RecordStream => "Périphérique CUDA et flux locaux",
                AcceleratorResource.PropagateXla => "Tenseur XLA",
                AcceleratorResource.PinIfNeeded or AcceleratorResource.PinCopy or AcceleratorResource.PinInto =>
                    "Allocateur de mémoire épinglée du pilote",
                _ => "Cache cuFFT du périphérique CUDA local"
            });
        if (Torch && Schema is { Name: "_cslt_sparse_mm_search", Overload: "" })
            return ("SearchInt8", "Mesure cuSPARSELt sur le GPU propriétaire");
        return ("", "");
    }
    private bool Torch => Contract.Id.Domain == "aten";
    private string Name => Schema.Name.ToLowerInvariant();

    private static bool Contains(string name, params ReadOnlySpan<string> terms)
    {
        foreach (var term in terms)
            if (name.Contains(term, StringComparison.Ordinal)) return true;
        return false;
    }

    private string Family()
    {
        var n = Name;
        if (Schema.Domain == "ai.onnx.ml") return ClassicalMl;
        if (Torch && (!TensorInterface() || Contains(n, "_test_", "_assert_", "_debug_", "_foobar", "_dep_token",
            "constrain_range") || n is "dict" or "items" or "__contains__")) return Language;
        if (Contains(n, "quantiz", "qlinear", "int8", "int4", "dequant", "_quant_", "zero_point", "fake_quant",
            "dynamic_quant", "fbgemm", "qscheme", "q_per_channel", "convinteger", "matmulinteger",
            "int_repr", "q_scale", "obs_fq")) return Quantization;
        if (Contains(n, "sparse", "coalesc", "_csr", "_csc", "_bsr", "_bsc", "_coo", "nested", "jagged",
            "_nnz", "spdiags", "spsolve", "to_dense", "hspmm", "sspaddmm") || n is "smm" or "native_norm") return Sparse;
        if (Contains(n, "backward", "gradient", "grad_", "_grad", "autograd", "optim", "adam", "adagrad", "sgd",
            "momentum", "loss", "dropout", "cross_entropy", "batch_norm_update", "_amp_", "_jvp") ||
            Schema.Domain == "ai.onnx.preview.training" || n is "grad") return "Entraînement et dérivées";
        if (Contains(n, "rand", "bernoulli", "multinomial", "poisson", "uniform", "manual_seed", "binomial",
            "sobol", "sample_dirichlet", "cauchy", "geometric", "log_normal", "rrelu", "exponential") ||
            n.TrimEnd('_') is "normal" or "normal_functional") return Sampling;
        if (Contains(n, "attention", "transformer", "scaled_dot", "rotary", "embedding", "position_bias",
            "kv_cache", "softmax", "hardmax", "lstm", "rnn", "gru", "sequence", "_sdp_", "_qkv", "tfidf"))
            return "Transformeurs et séquences";
        if (Contains(n, "fft", "dft", "stft", "window", "spectro", "melweight", "complex", "polar",
            "view_as_real", "conj") || n is "imag" or "angle" or "chalf" or "isreal") return Signal;
        if (Contains(n, "conv", "pool", "upsampl", "interpolat", "resiz", "grid_sampl", "gridsampl",
            "affine_grid", "affinegrid", "roi", "padding", "pad", "unfold", "im2col", "col2im", "pixel_shuffle",
            "pixel_unshuffle", "depthtospace", "spacetodepth", "nonmaxsuppression", "image", "channel_shuffle"))
            return "Vision et diffusion";
        if (Contains(n, "norm", "relu", "silu", "gelu", "elu", "sigmoid", "activation", "softplus",
            "hardtanh", "shrink", "mish", "threshold", "swish", "glu", "lrn")) return "Normalisation et activations";
        if (Contains(n, "matmul", "matrix", "linalg", "einsum", "linear", "gemm", "cholesky", "bmm",
            "addmm", "addmv", "triangular", "trilu", "svd", "eigen", "inverse", "dot", "tensordot", "_mm",
            "lu_", "geqrf", "orgqr", "ormqr", "pdist", "cdist", "euclidean_dist", "cross", "vander", "kron") ||
            n.TrimEnd('_') is "mm" or "mv" or "addr" or "outer" or "det" or "qr" or "solve" or "lu" or "tril"
                or "triu" or "ger" or "dist" or "trace")
            return "Algèbre linéaire";
        if (Contains(n, "index", "gather", "scatter", "select", "mask", "slice", "take", "nonzero",
            "where", "choose", "compress", "searchsorted", "bucketize", "one_hot", "onehot", "_indices") ||
            n.TrimEnd('_') is "put")
            return "Indexation et masques";
        if (Contains(n, "reduce", "sort", "topk", "argmax", "argmin", "cum", "prod", "sum", "mean", "median",
            "quantile", "hist", "bincount", "variance", "segment", "unique", "amin", "amax", "std", "var") ||
            Contains(n, "kthvalue", "corrcoef", "trapezoid", "trapz", "all_true", "any_true") ||
            n is "any" or "all" or "max" or "min" or "mode" or "cov" or "diff") return "Réductions, statistiques et tri";
        if (Contains(n, "shape", "view", "transpose", "concat", "stack", "split", "chunk", "flatten", "squeeze",
            "expand", "broadcast", "permute", "strid", "repeat", "tile", "narrow", "diagonal", "movedim", "roll",
            "flip", "rot90", "unbind", "swap", "unsqueeze", "reshape", "diag", "meshgrid", "atleast_", "align_",
            "batch_dim", "sym_size", "numel") || n is "cat" or "size" or "dim") return "Formes, vues et assemblage";
        if (Contains(n, "empty", "fill", "zeros", "ones", "full", "arange", "linspace", "constant", "eye",
            "scalar_tensor", "new_", "cast", "copy", "clone", "rand", "bernoulli", "uniform", "poisson",
            "multinomial", "to_sparse", "from_numpy", "as_tensor", "type_as", "logspace", "zero", "implicit",
            "list_to_tensor", "tensor_to_list") || n is "to" or "_to_copy" or "tensor" or "range" or "bool" or "int")
            return "Création et conversions";
        if (Contains(n, "special_", "_foreach_", "bitwise", "logical", "shift", "div", "sqrt", "mod", "sign", "lerp",
            "floor", "ceil", "round", "float", "pow", "clamp", "log", "trunc", "sin", "cos", "tan", "erf", "gamma",
            "remainder", "equal", "greater", "less", "abs", "reciprocal", "isfinite", "isinf", "isnan") ||
            Contains(n, "allclose", "isclose", "isneginf", "isposinf", "heaviside", "nextafter", "nan_to_num",
                "clip", "ldexp", "frexp") ||
            n.TrimEnd('_') is "ne" or "gt" or "ge" or "le" or "lt" or "eq" or "add" or "sub" or "mul" or "exp"
                or "and" or "or" or "xor" or "neg" or "fix" or "fmax" or "fmin" or "gcd" or "lcm" or "hypot" or "i0")
            return "Arithmétique et prédicats";
        return "Autres contrats à examiner";
    }

    private bool TensorInterface() => Schema.Inputs.Concat(Schema.Outputs)
        .Any(p => p.Type.Contains("Tensor", StringComparison.Ordinal));

    private string Route(string family)
    {
        var n = Name;
        if (Schema.Deprecated) return Obsolete;
        if (Contains(n, "cuda", "cudnn", "miopen", "mkldnn", "onednn", "fbgemm", "xnnpack", "vulkan",
            "metal", "_mps", "mps_", "xpu_", "_xpu", "_cpu", "cpu_", "nnpack", "cublas", "hip_", "xla",
            "_triton_", "_pin_memory", "is_pinned", "get_device")) return Platform;
        if (family == Language || !Torch && Contains(n, "sequence", "optional", "string") ||
            n is "if" or "loop" or "scan") return Structure;
        if (family == Sampling || Contains(n, "dropout", "autograd", "optimizer", "adam", "sgd", "adagrad",
            "momentum", "from_file", "storage_", "update_scale") || n.TrimEnd('_') is "set" or "backward") return Effect;
        if (family is Sparse or Quantization or Signal or ClassicalMl ||
            Contains(n, "flash_attention", "efficient_attention")) return Kernel;
        if (Schema.WritesState) return Mutation;
        if (Contract.HasAliases) return Alias;
        if (Torch && !Schema.Outputs.Any(p => p.Type.Contains("Tensor", StringComparison.Ordinal))) return Structure;
        return Composition;
    }

    internal static void Write(string directory, IReadOnlyList<PendingSignature> pending, string desktop, string extended)
    {
        var rows = pending.Select(s =>
        {
            string family = s.Family();
            return (Item: s, Family: family, Route: s.Route(family));
        }).OrderBy(r => r.Family, StringComparer.Ordinal).ThenBy(r => r.Route, StringComparer.Ordinal)
            .ThenBy(r => r.Item.Contract.Id.ToString(), StringComparer.Ordinal).ToArray();
        if (rows.Select(r => r.Item.Contract.Id).Distinct().Count() != rows.Length)
            throw new InvalidDataException("Duplicate remaining signature.");
        var reviews = SignatureReview.Classify(pending, OperationCatalog.Standard.Enumerate());
        var checks = pending.ToDictionary(s => s.Contract.Id, s => ConversionCheck.Inspect(s.Schema));
        using var details = new StreamWriter(Path.Combine(directory, "remaining.csv"), false, new UTF8Encoding(true));
        Row("Identifiant du contrat", "Famille indicative", "Contrainte dominante", "Écriture", "Alias",
            "CPU " + desktop, "DirectML " + desktop, "CPU " + extended, "Décision structurelle", "Preuve",
            "Contrat de référence", "Adaptateur de référence", "Contraintes du schéma", "Commande locale", "Ressource requise");
        foreach (var (item, family, route) in rows)
        {
            var review = reviews[item.Contract.Id];
            string reference = review.Reference == null ? "" :
                reviews.ContainsKey(review.Reference.Id) ? "à traiter" : "sous conditions";
            Row(item.Contract.Id.ToString(), family, route, item.Schema.WritesState ? "oui" : "non",
                item.Contract.HasAliases ? "oui" : "non", item.Cpu, item.DirectMl, item.ExtendedCpu,
                review.Decision, review.Evidence, review.Reference?.Id.ToString() ?? "", reference,
                string.Join(" · ", checks[item.Contract.Id].Select(c => $"{c.Title} ({c.Evidence})")),
                item.Resource().Command, item.Resource().Requirement);
        }

        using var md = new StreamWriter(Path.Combine(directory, "remaining.md"), false, new UTF8Encoding(false));
        md.WriteLine("# InfiniteGPU · Signatures sans adaptateur commun");
        md.WriteLine();
        md.WriteLine($"Le catalogue compte {rows.Length} signatures à examiner, dont {rows.Count(r => r.Item.Torch)} ATen et {rows.Count(r => !r.Item.Torch)} ONNX. Chaque identifiant apparaît une fois dans le [détail par contrat](remaining.csv). Le [catalogue](operations.csv) fournit les arguments et les types.");
        md.WriteLine();
        var local = rows.Where(r => r.Item.Resource().Command.Length > 0).ToArray();
        if (local.Length > 0)
        {
            md.WriteLine("## Commandes liées au matériel du propriétaire");
            md.WriteLine();
            md.WriteLine($"Ces {local.Length} commandes ont une interface C# réservée au fournisseur local. Un périphérique absent ou une ressource incompatible entraîne un refus. Le total des calculs portables et les mesures de performances les excluent.");
            md.WriteLine();
            md.WriteLine("| Signature | Commande C# | Ressource requise |");
            md.WriteLine("| --- | --- | --- |");
            foreach (var row in local)
            {
                var (command, requirement) = row.Item.Resource();
                md.WriteLine($"| `{row.Item.Contract.Id}` | `{command}` | {requirement} |");
            }
            md.WriteLine();
        }
        md.WriteLine("Le classement utilise les noms des opérateurs et la structure des schémas. Il oriente la revue technique. Une opération de diffusion peut aussi servir dans un transformeur. Une composition proposée doit encore prouver ses types, ses formes, ses effets et ses résultats numériques.");
        md.WriteLine();
        md.WriteLine("## Répartition par preuve de schéma");
        md.WriteLine();
        md.WriteLine("La colonne « Décision structurelle » attribue une seule catégorie par contrat. Le détail fournit le motif exact et, pour chaque variante rapprochée, l’identifiant du contrat de référence. Les noms sont comptés par domaine et peuvent apparaître dans plusieurs catégories.");
        md.WriteLine();
        md.WriteLine("| Décision | ATen | ONNX | Signatures | Noms distincts |");
        md.WriteLine("| --- | ---: | ---: | ---: | ---: |");
        foreach (var group in rows.GroupBy(r => reviews[r.Item.Contract.Id].Decision).OrderBy(g => g.Key, StringComparer.Ordinal))
            md.WriteLine($"| {group.Key} | {group.Count(r => r.Item.Torch)} | {group.Count(r => !r.Item.Torch)} | {group.Count()} | {group.Select(r => (r.Item.Schema.Domain, r.Item.Schema.Name)).Distinct().Count()} |");
        md.WriteLine();
        int adaptedReferences = reviews.Values.Count(r => r.Reference != null && !reviews.ContainsKey(r.Reference.Id));
        int tuples = rows.Count(r => reviews[r.Item.Contract.Id].Reference != null && r.Item.Schema.Outputs.Length > 1);
        md.WriteLine($"Les variantes ATen rapprochées ont les mêmes arguments de calcul, positions, types, attributs et valeurs par défaut. La comparaison isole les destinations écrites. Pour {tuples} variantes à plusieurs résultats, elle vérifie aussi un alias distinct par sortie. Parmi toutes les variantes, {adaptedReferences} renvoient à un contrat ayant déjà un adaptateur sous conditions. L’exclusivité des écritures et les formes exigent toujours une validation indépendante. Les révisions ONNX restent distinctes.");
        md.WriteLine();
        md.WriteLine($"Une plateforme nommée est un segment explicite du nom ATen. Le catalogue ne garantit ni la présence du fournisseur ni un noyau installé. Les appels hors interface comprennent les schémas obsolètes, les révisions remplacées avant ou à l’opset minimal et les appels qui ne peuvent pas circuler tels quels dans une région. TensorSpec accepte les types {SignatureReview.RegionTypeNames}.");
        md.WriteLine();
        md.WriteLine("Un appel qui produit un tenseur sans autre tenseur en entrée peut nécessiter un constructeur, une constante ou une lecture sur l’hôte. Vérifier les effets et la mémoire avant cette conversion. Un sous-graphe de contrôle demande une exécution qui préserve les branches et les boucles.");
        md.WriteLine();
        md.WriteLine("Les contrats de calcul à traiter incluent notamment les noyaux spécialisés sans preuve de rapprochement. La nécessité de chaque opération dépend du graphe du modèle.");
        md.WriteLine();
        md.WriteLine("## Vérifications imposées par les schémas");
        md.WriteLine();
        md.WriteLine("Un même schéma peut cumuler plusieurs contraintes. Le détail cite les paramètres ou les ports concernés. Une case vide ne garantit ni la pureté ni la compatibilité avec un moteur.");
        md.WriteLine();
        md.WriteLine("| Indice | Signatures | À contrôler |");
        md.WriteLine("| --- | ---: | --- |");
        foreach (var group in checks.Values.SelectMany(c => c).GroupBy(c => c.Title)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal))
            md.WriteLine($"| {group.Key} | {group.Count()} | {group.First().Action} |");
        md.WriteLine();
        md.WriteLine("## Priorités de vérification");
        md.WriteLine();
        md.WriteLine("Ces sélections de signatures sans contrainte détectée d’écriture ou de plateforme ciblent des usages courants. Les volumes incluent les différentes révisions et surcharges. Ils ne mesurent pas la fréquence d’utilisation dans les modèles.");
        md.WriteLine();
        md.WriteLine("| Usage | Contrats à examiner | Exemples présents | Contrôle numérique prioritaire |");
        md.WriteLine("| --- | ---: | --- | --- |");
        Priority("Réseaux et diffusion", "Comparer la variance, les groupes, l’epsilon et les statistiques renvoyées.",
            "group_norm", "native_group_norm", "GroupNormalization", "instance_norm", "InstanceNormalization",
            "native_layer_norm", "BatchNormalization", "native_batch_norm", "_native_batch_norm_legit_no_training",
            "batch_norm_elemt", "batch_norm_stats", "_fused_rms_norm");
        Priority("Transformeurs", "Vérifier les masques complets, le décalage des positions et la mise à l’échelle.",
            "_masked_softmax", "_safe_softmax", "RotaryEmbedding", "_scaled_dot_product_attention_math",
            "_native_multi_head_attention", "embedding_bag", "_embedding_bag", "_embedding_bag_forward_only",
            "_pack_padded_sequence", "ReverseSequence", "TensorScatter");
        Priority("Décodage d’images", "Comparer les coordonnées, les bords, les facteurs d’échelle et les dimensions impaires.",
            "Pad", "constant_pad_nd", "Resize", "upsample_bilinear2d", "upsample_nearest2d", "pixel_shuffle",
            "DepthToSpace", "ConvTranspose", "conv_transpose2d", "upsample_bicubic2d", "_upsample_bicubic2d_aa",
            "_upsample_bilinear2d_aa", "adaptive_max_pool2d", "max_pool2d_with_indices", "RoiAlign",
            "DeformConv", "MaxUnpool", "CenterCropPad");
        Priority("Entraînement", "Comparer les gradients avec l’autograd natif, y compris les axes, les masques et les réductions.",
            "_log_softmax_backward_data", "_softmax_backward_data", "native_layer_norm_backward",
            "native_group_norm_backward", "mse_loss", "mse_loss_backward", "smooth_l1_loss", "smooth_l1_loss_backward",
            "linear_backward", "matmul_backward", "native_batch_norm_backward", "convolution_backward",
            "max_pool2d_with_indices_backward", "grid_sampler_2d_backward", "binary_cross_entropy_backward");
        Priority("Calcul dense CPU et accélérateurs", "Tester la diffusion des dimensions, les coefficients, les axes et les résultats multiples.",
            "baddbmm", "addbmm", "addmv", "Einsum", "einsum", "var_mean", "std_mean", "Trilu",
            "linalg_solve", "linalg_solve_triangular", "linalg_qr", "linalg_inv", "linalg_cholesky", "linalg_svd");
        Priority("Indices et statistiques", "Contrôler les ex æquo, les NaN, les dimensions qui dépendent des données et les indices.",
            "cummax", "cummin", "cumprod", "median", "nanmedian", "kthvalue", "quantile", "bucketize",
            "searchsorted", "NonZero", "Compress", "Unique");
        md.WriteLine();
        md.WriteLine("## Familles à examiner");
        md.WriteLine();
        md.WriteLine("| Famille | ATen | ONNX | Total | Compositions à étudier | Exemples parmi les compositions |");
        md.WriteLine("| --- | ---: | ---: | ---: | ---: | --- |");
        foreach (var group in rows.GroupBy(r => r.Family).OrderByDescending(g => g.Count()))
        {
            var candidates = group.Where(r => r.Route == Composition).ToArray();
            var examples = candidates.GroupBy(r => r.Item.Schema.Name).OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.Ordinal).Take(5).Select(g => $"`{g.Key}`");
            md.WriteLine($"| {group.Key} | {group.Count(r => r.Item.Torch)} | {group.Count(r => !r.Item.Torch)} | {group.Count()} | {candidates.Length} | {string.Join(", ", examples)} |");
        }
        md.WriteLine();
        md.WriteLine("## Contraintes dominantes");
        md.WriteLine();
        md.WriteLine("Chaque contrat reçoit une seule contrainte dominante. Les écritures et les alias restent visibles séparément dans le CSV. Un nom de plateforme explicite appelle une vérification de la version et du fournisseur. Les opérateurs du langage peuvent rester dans l’interpréteur.");
        md.WriteLine();
        foreach (var group in rows.GroupBy(r => r.Route).OrderByDescending(g => g.Count()))
            md.WriteLine($"- {group.Key} · {group.Count()} signatures, dont {group.Count(r => r.Item.Torch)} ATen et {group.Count(r => !r.Item.Torch)} ONNX");
        md.WriteLine();
        md.WriteLine("## Indices de disponibilité des noyaux ONNX");
        md.WriteLine();
        md.WriteLine($"Sur les signatures ONNX restantes, au moins une contrainte de type dense a une entrée CPU pour {rows.Count(r => r.Item.Cpu.Length != 0)} signatures et une entrée DirectML pour {rows.Count(r => r.Item.DirectMl.Length != 0)} dans ORT {desktop}. Le profil CPU {extended} en signale {rows.Count(r => r.Item.ExtendedCpu.Length != 0)}. Seules la compilation et une sonde numérique sur la cible peuvent qualifier un calcul. Les cellules ATen restent vides car ces catalogues de noyaux décrivent ONNX.");

        void Priority(string usage, string check, params string[] names)
        {
            var matches = rows.Where(row => row.Route == Composition &&
                reviews[row.Item.Contract.Id].Decision == SignatureReview.Adapt &&
                names.Contains(row.Item.Schema.Name, StringComparer.Ordinal)).ToArray();
            if (matches.Length == 0) return;
            var present = names.Where(name => matches.Any(r => r.Item.Schema.Name == name)).Select(name => $"`{name}`");
            md.WriteLine($"| {usage} | {matches.Length} | {string.Join(", ", present)} | {check} |");
        }

        void Row(params string[] fields) =>
            details.WriteLine(string.Join(',', fields.Select(value => "\"" + value.Replace("\"", "\"\"") + "\"")));
    }
}
