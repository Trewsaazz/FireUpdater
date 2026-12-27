# Dot-source this. Downloads a file whole or not at all, and tries again when the server has a bad moment.
$ProgressPreference = 'SilentlyContinue' # Windows PowerShell's progress bar slows downloads a lot
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

function Save-Download([string]$Url, [string]$File) {
    New-Item -ItemType Directory -Force (Split-Path $File) | Out-Null
    for ($attempt = 1; ; $attempt++) {
        # SourceForge answers a browser with a page instead of the file.
        try { Invoke-WebRequest -Uri $Url -OutFile "$File.part" -UseBasicParsing -UserAgent 'curl/8' -ErrorAction Stop; break }
        catch {
            if ($attempt -eq 4) { throw }
            Write-Host "  $($_.Exception.Message) Trying again."
            Start-Sleep -Seconds (10 * $attempt)
        }
    }
    Move-Item "$File.part" $File -Force
}
