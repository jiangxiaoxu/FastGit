#requires -Version 7.2
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../../..")

# Use the worktree, including new files, but keep Git's spelling even on Windows.
$files = @(git -C $root -c core.quotePath=false ls-files --cached --others --exclude-standard)
if ($LASTEXITCODE) { throw 'Cannot list repository files.' }
$targets = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$null = $targets.Add('.')
foreach ($file in $files) {
	while ($file -and $targets.Add($file)) {
		$file = [IO.Path]::GetDirectoryName($file).Replace('\', '/')
	}
}

# Use PowerShell's bundled Markdig. ConvertFrom-Markdown defaults to ASCII IDs.
$builder = [Markdig.MarkdownPipelineBuilder]::new()
$null = [Markdig.MarkdownExtensions]::UseAutoIdentifiers($builder, [Markdig.Extensions.AutoIdentifiers.AutoIdentifierOptions]::GitHub)
$null = [Markdig.MarkdownExtensions]::UsePipeTables($builder)
$null = [Markdig.MarkdownExtensions]::UsePreciseSourceLocation($builder)
$pipeline = $builder.Build()
$reference = [regex]'\G\[[^\[\]\r\n]+\](\[[^\[\]\r\n]*\])'
$headings = @{}
$docs = $files -cmatch '^(?:README\.md|AGENTS\.md|contrib/fastgit/(?:[^/]+|docs/.+)\.md)$'
$links = foreach ($doc in $docs) {
	if (![IO.File]::Exists("$root/$doc")) { continue }
	$headings[$doc] = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
	$text = [IO.File]::ReadAllText("$root/$doc")
	$tree = [Markdig.Markdown]::Parse($text, $pipeline)
	$pending = $null
	foreach ($node in [Markdig.Syntax.MarkdownObjectExtensions]::Descendants($tree)) {
		if ($node -is [Markdig.Syntax.HeadingBlock]) {
			$id = [Markdig.Renderers.Html.HtmlAttributesExtensions]::GetAttributes($node).Id
			$null = $headings[$doc].Add($id)
		}
		# Check each reference at its definition, including unused definitions.
		elseif ($node -is [Markdig.Syntax.LinkReferenceDefinition] -or
			($node -is [Markdig.Syntax.Inlines.LinkInline] -and !$node.Reference)) {
			if ($node.Url -notmatch '^(?:[a-z][a-z0-9+.-]*:|//)' -or $node.Url -match '^(?:file|[a-z]):') {
				@{ File = $doc; Line = $node.Line + 1; Url = $node.Url }
			}
		}
		# Both opening brackets must be literal. In [label][text](url)
		# the second one starts a valid link.
		elseif ($node -is [Markdig.Syntax.Inlines.LinkDelimiterInline] -or
			($node -is [Markdig.Syntax.Inlines.LiteralInline] -and $node.Content.ToString() -eq '[')) {
			if ($pending.Success -and $pending.Groups[1].Index -eq $node.Span.Start) {
				$line = $text.Substring(0, $pending.Index).Split("`n").Length
				@{ File = $doc; Line = $line; Url = $pending.Value; Problem = 'undefined reference' }
				$pending = $null
			} else {
				$pending = $reference.Match($text, $node.Span.Start)
			}
		}
	}
}
if (!$headings.Count) { throw 'No FastGit documentation found in this worktree.' }

function Get-LinkProblem($doc, $url) {
	$path, $fragment = $url -split '#', 2
	if ($doc -eq 'contrib/fastgit/PORTABLE.md' -and $path) {
		return 'the installed guide can only link locally to its own headings'
	}
	$path = [Uri]::UnescapeDataString(($path -split '\?', 2)[0])
	$target = $doc
	if ($path) {
		if ($path.Contains([char]0)) { return 'invalid path' }
		if ($path -match '^(?:file:|[a-z]:|/)' -or $path.Contains('\')) {
			return 'expected a relative path with forward slashes'
		}
		$base = [IO.Path]::GetDirectoryName("$root/$doc")
		$full = [IO.Path]::GetFullPath($path, $base)
		$target = [IO.Path]::GetRelativePath($root, $full).Replace('\', '/').TrimEnd('/')
		if (!$targets.Contains($target) -or !(Test-Path -LiteralPath $full)) {
			return 'missing target or incorrect case'
		}
	}
	if ($fragment -and $headings.ContainsKey($target) -and
		!$headings[$target].Contains([Uri]::UnescapeDataString($fragment))) {
		return 'missing heading'
	}
}

$failed = $false
foreach ($link in $links) {
	$problem = $link.Problem ?? (Get-LinkProblem $link.File $link.Url)
	if ($problem) {
		[Console]::Error.WriteLine("$($link.File):$($link.Line): $problem - $($link.Url)")
		$failed = $true
	}
}
if ($failed) { exit 1 }
"Checked $($links.Count) local links in $($headings.Count) FastGit documents."
