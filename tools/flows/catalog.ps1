#requires -Version 7.5
using namespace System.Linq
using namespace Microsoft.CodeAnalysis
using namespace Microsoft.CodeAnalysis.CSharp
using namespace Microsoft.CodeAnalysis.CSharp.Syntax

# Syntax-only catalogue. Never load a target assembly or run code from -Root.
param([Parameter(Mandatory)][string]$Root)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$Root = (Resolve-Path -LiteralPath $Root).Path

function Get-SourceRef($node, [switch]$Single) {
    $span = $node.GetLocation().GetLineSpan()
    $start = $span.StartLinePosition.Line + 1
    if ($Single) { return "${file}:$start" }
    return "${file}:$start-$($span.EndLinePosition.Line + 1)"
}

function Format-Declaration([string]$text) {
    return (($text -replace '(?m)^\s*//.*$', '' -replace '\s+', ' ').Trim() -replace ';$', '').Replace('( ', '(').Replace(' )', ')')
}

function Get-MemberSignature($member) {
    $text = $member.ToString()
    $body = $member.Body ?? $member.ExpressionBody
    if ($body) { $text = $text.Substring(0, $body.SpanStart - $member.SpanStart) }
    Format-Declaration $text
}

function Get-MethodSignature($method) {
    # Remove comments as Roslyn trivia, preserving whitespace inside string literals.
    $signature = $method.WithAttributeLists([SyntaxFactory]::List[AttributeListSyntax]()).WithBody($null).WithExpressionBody($null)
    $strip = [Func[SyntaxTrivia,SyntaxTrivia,SyntaxTrivia]]{ [SyntaxTrivia]::new() }
    $signature = [SyntaxNodeExtensions]::ReplaceTrivia[MethodDeclarationSyntax]($signature, $signature.DescendantTrivia(), $strip)
    [SyntaxNodeExtensions]::NormalizeWhitespace[MethodDeclarationSyntax]($signature, '', ' ', $false).ToString().TrimEnd(';')
}

function Get-MethodEntry($method) {
    $qualified = ($method.ExplicitInterfaceSpecifier?.DescendantTokens().Text -join '') + $method.Identifier.ValueText
    $space = @()
    foreach ($owner in $method.Ancestors()) {
        if ($owner -is [TypeDeclarationSyntax]) {
            $qualified = $owner.Identifier.ValueText + '.' + $qualified
        } elseif ($owner -is [BaseNamespaceDeclarationSyntax]) {
            $space = @($owner.Name.DescendantTokens().Text -join '') + $space
        }
    }
    $scope = if ($space) { $space -join '.' } else { $file.Split('/')[1] }
    $helper = $method.Parent -isnot [InterfaceDeclarationSyntax] -and !$method.ExplicitInterfaceSpecifier -and
        'public' -cnotin $method.Modifiers.Text -and 'protected' -cnotin $method.Modifiers.Text
    [ordered]@{name=$qualified; sub=$scope; ref=Get-SourceRef $method; helper=$helper
        members=@(Get-MethodSignature $method); links=@()}
}

function Get-PageEntries([string]$source) {
    $deps = @([regex]::Matches($source, '(?m)^[ \t]*@inject\s+(\S+)\s+\S+') | ForEach-Object { $_.Groups[1].Value })
    foreach ($match in [regex]::Matches($source, '(?m)^[ \t]*@page\s+"([^"]+)"')) {
        $line = ($source.Substring(0, $match.Index) -split "\n").Length
        [ordered]@{name=$match.Groups[1].Value; sub=[IO.Path]::GetFileName($file)
            ref="${file}:$line"; members=$deps; links=@()}
    }
}

function Get-EventEntries($type) {
    foreach ($field in [Enumerable]::OfType[FieldDeclarationSyntax]($type.Members)) {
        if ('const' -cnotin $field.Modifiers.Text) { continue }
        foreach ($variable in $field.Declaration.Variables) {
            $value = $variable.Initializer.Value
            if ($value -is [LiteralExpressionSyntax] -and $value.Token.Value -is [string] -and !$value.Token.ValueText.EndsWith('.')) {
                [ordered]@{name=$value.Token.ValueText; sub=$variable.Identifier.ValueText
                    ref=Get-SourceRef $field; members=@(); links=@()}
            }
        }
    }
}

function Get-ResponseShape($handler, $verb) {
    $form = $handler.ToString().Contains('.ReadFormAsync(')
    if (!$form -and ($verb -ne 'GET' -or $handler.ParameterList.Parameters.Count)) { return }
    foreach ($obj in [Enumerable]::OfType[AnonymousObjectCreationExpressionSyntax]($handler.DescendantNodes())) {
        $names = @($obj.Initializers | ForEach-Object {
            $_.NameEquals.Name.Identifier.ValueText ?? $_.Expression.Identifier.ValueText ?? $_.Expression.Name.Identifier.ValueText
        })
        if ($names.Count -lt 2) { continue }
        $shape = '{ ' + ($names -join ', ') + ' }'
        if ($form) { return "multipart/form-data · file → $shape" }
        if ($obj.Parent -is [LambdaExpressionSyntax]) { return $shape + '[]' }
        return $shape
    }
}

function Get-RouteEntry($call, $verb, $methods) {
    $argsList = $call.ArgumentList.Arguments
    $path = $argsList[0].Expression
    if ($path -isnot [LiteralExpressionSyntax]) { throw "Expected a literal route at $(Get-SourceRef $call)" }
    $handler = $argsList[1].Expression
    $params = $handler.ParameterList ?? $handler.Parameter ?? $handler
    $names = @()
    $results = @()
    foreach ($action in [Enumerable]::OfType[InvocationExpressionSyntax]($handler.DescendantNodes())) {
        $target = $action.Expression.ToString()
        if ($target -cmatch '^Results\.(\w+)$') { $results += $Matches[1] }
        if ($methods.ContainsKey($target)) {
            $body = $methods[$target].ToString()
            if ($body -cmatch '=>\s*Results\.(\w+)\(') { $results += $Matches[1] }
            if ($body -cmatch 'JsonSerializer\.Deserialize<(\w+)>') { $names += $Matches[1] }
        }
    }
    $result = ($results | Sort-Object -Unique -Culture en-US) -join ', '
    if (!$verb) {
        $verb = 'WS'
        $codes = [regex]::Matches($handler.ToString(), 'StatusCodes\.Status(\d+)') | ForEach-Object { $_.Groups[1].Value }
        $result = 'WebSocket'
        if ($codes) { $result += ' · HTTP ' + ($codes -join ' / ') }
    }
    [ordered]@{name="$verb $($path.Token.ValueText)"; sub=Format-Declaration $params
        ref=Get-SourceRef $call; members=@(Get-ResponseShape $handler $verb); links=@(); results=$result
        types=@([Enumerable]::OfType[IdentifierNameSyntax]($params.DescendantNodes()) | ForEach-Object { $_.Identifier.ValueText }) + $names}
}

# Resolve positional DTOs after every file has been indexed. Follow nested
# types once, even when a collection refers back to its containing record.
function Add-RouteRecords($route) {
    $queue = [Collections.Generic.Queue[string]]::new([string[]]$route.types)
    $route.Remove('types')
    $seen = [Collections.Generic.HashSet[string]]::new()
    while ($queue.Count) {
        $name = $queue.Dequeue()
        if (!$records.ContainsKey($name) -or !$seen.Add($name)) { continue }
        $record = $records[$name]
        $route.members += $record.signature
        $route.links += ,@($name, $record.ref)
        foreach ($type in [Enumerable]::OfType[IdentifierNameSyntax]($record.params.DescendantNodes())) {
            $queue.Enqueue($type.Identifier.ValueText)
        }
    }
}

$interfaces = @()
$pages = @()
$signals = @()
$events = @()
$routes = @()
$methodEntries = [Collections.Generic.List[object]]::new()
$records = @{}
$implementations = @{}
$files = [ordered]@{}
$paths = [string[]]@(Get-ChildItem -LiteralPath (Join-Path $Root src) -File -Recurse |
    Where-Object Extension -in '.cs','.razor' | ForEach-Object {
        [IO.Path]::GetRelativePath($Root, $_.FullName).Replace('\', '/')
    } | Where-Object { $_ -notmatch '/(obj|bin)/' })
[Array]::Sort($paths, [StringComparer]::Ordinal)

foreach ($file in $paths) {
    $source = [IO.File]::ReadAllText((Join-Path $Root $file))
    if ($file.EndsWith('.razor')) {
        $pages += @(Get-PageEntries $source)
        $files[$file] = @{source=$source}
        continue
    }
    $syntax = [CSharpSyntaxTree]::ParseText($source).GetRoot()
    $files[$file] = @{source=$source; syntax=$syntax}
    foreach ($type in [Enumerable]::OfType[TypeDeclarationSyntax]($syntax.DescendantNodes())) {
        $name = $type.Identifier.ValueText
        if ($type -is [InterfaceDeclarationSyntax]) {
            if ('public' -cin $type.Modifiers.Text) {
                $interfaces += [ordered]@{name=$name; sub=$file.Split('/')[2]; ref=Get-SourceRef $type
                    members=@($type.Members | ForEach-Object { Get-MemberSignature $_ }); links=@()
                    declarations=@(foreach ($member in $type.Members) {
                        # edge.member resolves non-generic methods only. Generic overloads need a source span.
                        $memberName = if ($member -is [MethodDeclarationSyntax] -and !$member.TypeParameterList) {
                            $member.Identifier.ValueText
                        } else { '' }
                        [ordered]@{name=$memberName; ref=Get-SourceRef $member}
                    })}
            }
            continue
        }
        if ($name -ceq 'DomainEventTypes') { $events += @(Get-EventEntries $type) }
        if ($type -is [RecordDeclarationSyntax] -and $type.ParameterList) {
            $records[$name] = @{signature=Format-Declaration ($name + $type.ParameterList.ToString())
                ref=Get-SourceRef $type; params=$type.ParameterList}
        }
        foreach ($base in $type.BaseList.Types) {
            $parent = ($base.Type.Right ?? $base.Type).Identifier.ValueText
            if (!$parent) { continue }
            $implementations[$parent] += ,@($name, (Get-SourceRef $type.Identifier -Single))
            if ($parent -ceq 'AgentEvent') {
                $signals += [ordered]@{name=$name; sub=$parent; ref=Get-SourceRef $type.Identifier -Single
                    members=@(Format-Declaration ($name + $type.ParameterList)); links=@()}
            }
        }
    }
    $methods = @{}
    foreach ($method in [Enumerable]::OfType[MethodDeclarationSyntax]($syntax.DescendantNodes())) {
        $methods[$method.Identifier.ValueText] = $method
        if ($method.Parent -is [TypeDeclarationSyntax] -and ($method.Body -or $method.ExpressionBody)) {
            $methodEntries.Add((Get-MethodEntry $method))
        }
    }
    if ($source -cnotmatch '\bapp\s*\.\s*Map') { continue }
    foreach ($call in [Enumerable]::OfType[InvocationExpressionSyntax]($syntax.DescendantNodes())) {
        if ($call.Expression.ToString() -cmatch '^app\s*\.\s*Map(Get|Post|Delete|Put|Patch)?$') {
            $routes += Get-RouteEntry $call ([string]$Matches[1]).ToUpperInvariant() $methods
        }
    }
}

foreach ($item in $interfaces) {
    if ($implementations.ContainsKey($item.name)) { $item.links = $implementations[$item.name] }
}
foreach ($route in $routes) { Add-RouteRecords $route }

# Group references by line, ignoring C# comments and string literals.
$symbols = @{}
foreach ($event in $events) { $symbols['DomainEventTypes.' + $event.sub] = $event }
foreach ($signal in $signals) { $symbols[$signal.name] = $signal }
if ($symbols.Count) {
    $pattern = '\b(?:' + (($symbols.Keys | ForEach-Object { [regex]::Escape($_) }) -join '|') + ')\b'
    foreach ($file in $files.Keys) {
        $unit = $files[$file]
        $lines = $unit.source -split "\n"
        $offset = 0
        for ($i = 0; $i -lt $lines.Count; $i++) {
            $line = $lines[$i]
            $start = $offset
            $offset += $line.Length + 1
            if ($line -cnotmatch $pattern -or $line -match '^\s*(//|@\*)') { continue }
            $seen = @{}
            foreach ($match in [regex]::Matches($line, $pattern)) {
                if ($unit.syntax -and $unit.syntax.FindToken($start + $match.Index, $false).SpanStart -ne ($start + $match.Index)) { continue }
                $item = $symbols[$match.Value]
                $ref = "${file}:$($i+1)"
                if ($ref -eq $item.ref -or $seen[$item.name]) { continue }
                $item.links += ,@("$([IO.Path]::GetFileName($file)) · $($i+1)", $ref)
                $seen[$item.name] = $true
            }
        }
    }
}
$catalog = [ordered]@{interfaces=@($interfaces | Sort-Object { $_.name } -Culture en-US)
    routes=$routes; pages=@($pages | Sort-Object { $_.name } -Culture en-US); events=$events; signals=$signals; methods=$methodEntries}
[Console]::WriteLine(($catalog | ConvertTo-Json -Depth 10 -Compress))
