// The smallest program that renders Markdown with the extensions of Douze, or without a library, writes its input.
var text = Console.In.ReadToEnd();

#if MARKDIG
Console.Out.Write(Markdig.Markdown.ToHtml(text, Markdig.MarkdownExtensions.Configure(new Markdig.MarkdownPipelineBuilder(), args.Length > 0 ? args[0] : "pipetables+footnotes").Build()));
#endif

#if MEZIANTOU
var options = new Meziantou.Framework.Markdown.MarkdownParseOptions { Extensions = Enum.Parse<Meziantou.Framework.Markdown.MarkdownExtensions>(args.Length > 0 ? args[0] : "PipeTables, Footnotes") };
Console.Out.Write(Meziantou.Framework.Markdown.MarkdownConverter.ToHtml(text, options, new() { MathRendering = Meziantou.Framework.Markdown.MarkdownMathRendering.MathMLStrict }));
#endif

#if NONE
Console.Out.Write(Enum.Parse<DayOfWeek>("Monday") + text + args.Length);
#endif
