# Builds NtfsRecover.exe with the C# compiler that ships with Windows (.NET Framework 4).
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $csc /nologo /optimize+ /utf8output /codepage:65001 /r:System.Management.dll /out:"$PSScriptRoot\NtfsRecover.exe" "$PSScriptRoot\NtfsRecover.cs"
