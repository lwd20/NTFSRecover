# Builds NTFSRecoverGUI.exe (the windowed version) with the C# compiler that ships with Windows (.NET Framework 4).
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $csc /nologo /optimize+ /utf8output /codepage:65001 /target:winexe /win32icon:"$PSScriptRoot\app.ico" /main:NtfsRecover.GuiApp `
    /r:System.Management.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll `
    /out:"$PSScriptRoot\NTFSRecoverGUI.exe" "$PSScriptRoot\NtfsRecover.cs" "$PSScriptRoot\FatVolumes.cs" "$PSScriptRoot\NtfsRecoverGui.cs"

