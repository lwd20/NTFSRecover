# Builds NTFSRecover.exe with the C# compiler that ships with Windows (.NET Framework 4).
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $csc /nologo /optimize+ /utf8output /codepage:65001 /win32icon:"$PSScriptRoot\app.ico" /r:System.Management.dll /out:"$PSScriptRoot\NTFSRecover.exe" "$PSScriptRoot\NtfsRecover.cs" "$PSScriptRoot\FatVolumes.cs"

