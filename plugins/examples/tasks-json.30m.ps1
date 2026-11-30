# <traywisp.title>Tasks demonstration (JSON)</traywisp.title>
# <traywisp.version>1.0</traywisp.version>
# <traywisp.author>TrayWisp contributors</traywisp.author>
# <traywisp.desc>Shows an invented task list with a badge, a nested menu and a refresh action. Demonstration data. Example plugin.</traywisp.desc>
# <traywisp.dependencies>PowerShell</traywisp.dependencies>
#
# The JSON output protocol from PowerShell: ConvertTo-Json writes every string, so nothing is quoted by hand.
# Works with Windows PowerShell 5.1 and PowerShell 7. The tasks are demonstration data.
# The file name sets a thirty-minute refresh interval: tasks-json.30m.ps1.

# Before the first output: Windows PowerShell keeps the encoding of its first write.
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)

$tasks = @(
    @{ Name = 'Water the plants'; Done = $true }
    @{ Name = 'Read "Release notes"'; Done = $false }
    @{ Name = 'Back up C:\Users\Example'; Done = $false }
)
$open = @($tasks | Where-Object { -not $_.Done })

$children = @()
foreach ($task in $tasks) {
    $children += [ordered]@{ type = 'item'; text = $task.Name; checked = $task.Done }
}

$output = [ordered]@{
    titles = @(
        [ordered]@{
            text   = 'Tasks'
            format = [ordered]@{ tooltip = 'Demonstration data' }
            visual = [ordered]@{ icon = 'check'; badge = [string]$open.Count }
        }
    )
    items  = @(
        [ordered]@{ type = 'item'; text = ('Open tasks: ' + $open.Count); disabled = $true }
        [ordered]@{ type = 'item'; text = 'All tasks'; children = $children }
        [ordered]@{ type = 'separator' }
        [ordered]@{ type = 'item'; text = 'Refresh now'; action = [ordered]@{ type = 'refresh' } }
    )
}

Write-Output 'TRAYWISP-JSON/1'
Write-Output (ConvertTo-Json -InputObject $output -Depth 10)
