---
title: Type information
description: Code samples with the types of their symbols.
---
What a `hover-*` step adds to a sample, written here so that the site builds without a language server.

A block of one line:

<pre data-lang="cs" data-twoslash="{&quot;code&quot;:&quot;var widgets = await catalog.FindByNameAsync(name);&quot;,&quot;nodes&quot;:[{&quot;type&quot;:&quot;hover&quot;,&quot;start&quot;:4,&quot;length&quot;:7,&quot;line&quot;:0,&quot;character&quot;:4,&quot;text&quot;:&quot;(local variable) IReadOnlyDictionary&lt;string, IReadOnlyList&lt;Widget&gt;&gt; widgets&quot;},{&quot;type&quot;:&quot;hover&quot;,&quot;start&quot;:28,&quot;length&quot;:15,&quot;line&quot;:0,&quot;character&quot;:28,&quot;text&quot;:&quot;Task&lt;IReadOnlyDictionary&lt;string, IReadOnlyList&lt;Widget&gt;&gt;&gt; WidgetCatalog.FindByNameAsync(string name, WidgetSearchOptions? options = null, IProgress&lt;WidgetSearchProgress&gt;? progress = null, CancellationToken cancellationToken = default)&quot;,&quot;docs&quot;:&quot;Finds the widgets whose name starts with a text, grouped by the catalog that has them.&quot;}]}"><code>var widgets = await catalog.FindByNameAsync(name);</code></pre>

A line that is wider than the page, with a symbol at its end:

<pre data-lang="cs" data-twoslash="{&quot;code&quot;:&quot;var widgets = await catalog.FindByNameAsync(\&quot;a name that is long enough to make the line wider than the text of the page, on a wide screen too\&quot;, options, progress, cancellationToken);&quot;,&quot;nodes&quot;:[{&quot;type&quot;:&quot;hover&quot;,&quot;start&quot;:164,&quot;length&quot;:17,&quot;line&quot;:0,&quot;character&quot;:164,&quot;text&quot;:&quot;Task&lt;IReadOnlyDictionary&lt;string, IReadOnlyList&lt;Widget&gt;&gt;&gt; WidgetCatalog.FindByNameAsync(string name, WidgetSearchOptions? options = null, IProgress&lt;WidgetSearchProgress&gt;? progress = null, CancellationToken cancellationToken = default)&quot;,&quot;docs&quot;:&quot;Finds the widgets whose name starts with a text, grouped by the catalog that has them.&quot;}]}"><code>var widgets = await catalog.FindByNameAsync(&quot;a name that is long enough to make the line wider than the text of the page, on a wide screen too&quot;, options, progress, cancellationToken);</code></pre>
