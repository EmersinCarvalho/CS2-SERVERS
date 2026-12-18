using Xunit;

// WPF Application.Current e Resources.MergedDictionaries partilham estado global de tema (.NET 10 ThemeManager);
// serializar os testes Desktop evita corridas entre classes paralelas e leva < 1s no total.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
