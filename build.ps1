$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Push-Location $root
try {
    # Сборка не сможет перезаписать exe, пока виджет запущен.
    Get-Process CpuRamMonitor -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 500

    # Убираем файлы прошлой сборки, чтобы в dist не остались лишние DLL.
    if (Test-Path .\dist) {
        Remove-Item .\dist\* -Recurse -Force -ErrorAction SilentlyContinue
    }

    # .NET Framework 4.8: маленький одиночный exe, который работает и на Windows 7,
    # и на Windows 10/11. На Windows 10/11 .NET 4.8 уже входит в систему.
    dotnet publish .\CpuRamMonitor.csproj `
        -c Release `
        -o .\dist

    Write-Host ""
    Write-Host "Готово: $root\dist\CpuRamMonitor.exe"
}
finally {
    Pop-Location
}
