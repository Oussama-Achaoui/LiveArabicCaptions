$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
$oldTemp = $env:TEMP
$oldTmp = $env:TMP
try {
    $env:TEMP = Join-Path $PSScriptRoot 'temp'
    $env:TMP = $env:TEMP
    New-Item -ItemType Directory -Force -Path $env:TEMP | Out-Null
    $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
    $compiler = Join-Path $framework 'csc.exe'
    $common = @('/nologo', '/codepage:65001', '/target:winexe', '/platform:x64', '/optimize+',
                '/reference:System.IO.Compression.dll,System.IO.Compression.FileSystem.dll,System.Web.Extensions.dll',
                '/resource:wheels.lock,wheels.lock', '/resource:captions.py,captions.py',
                '/resource:whisper_cpu.py,whisper_cpu.py', '/resource:downloads/continuous-test.wav,continuous-test.wav')
    & $compiler @common "/lib:$framework\WPF" '/reference:PresentationCore.dll,PresentationFramework.dll,WindowsBase.dll,System.Xaml.dll' '/resource:Conversation.xaml,Conversation.xaml' '/out:ArabicLiveTranslator.exe' PortableSetup.cs Conversation.cs
    if ($LASTEXITCODE -ne 0) { throw 'Conversation view build failed.' }
    & $compiler @common '/reference:System.Drawing.dll,System.Windows.Forms.dll' '/out:LiveArabicCaptions.exe' PortableSetup.cs CaptionWindow.cs
    if ($LASTEXITCODE -ne 0) { throw 'Two-caption view build failed.' }
} finally {
    $env:TEMP = $oldTemp
    $env:TMP = $oldTmp
    Pop-Location
}
