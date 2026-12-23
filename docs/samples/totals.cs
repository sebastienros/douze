// The sample of docs/_content/douze/guide/test-samples.md: 'douze test' runs the file, the page shows the region.
using System.Globalization;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

// #region total
(string Name, decimal Price)[] lines = [("Apples", 3), ("Pears", 4.5m)];

Console.WriteLine($"{lines.Sum(x => x.Price):0.00}");
// #endregion
