# The main checkout of the repository, also from a worktree: .deps is in it, and the build folder beside it.
$repo = Split-Path $PSScriptRoot -Parent
$git = Join-Path $repo '.git'
# A worktree has a file there: "gitdir: <main checkout>/.git/worktrees/<name>".
if ((Test-Path $git -PathType Leaf) -and (Get-Content $git -TotalCount 1) -match '^gitdir: (.+)[\\/]\.git[\\/]worktrees[\\/]') {
    (Resolve-Path -LiteralPath $Matches[1]).ProviderPath
}
else { $repo }
