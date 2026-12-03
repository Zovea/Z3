Option Explicit
Dim shell, fs, appRoot, command
If WScript.Arguments.Count <> 1 Then WScript.Quit 1
Set shell = CreateObject("WScript.Shell")
Set fs = CreateObject("Scripting.FileSystemObject")
appRoot = fs.GetParentFolderName(WScript.ScriptFullName)
shell.Environment("Process")("UNIRIPPER_NO_DASH") = "1"
command = """" & shell.ExpandEnvironmentStrings("%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe") & """ -NoProfile -ExecutionPolicy Bypass -File """ & fs.BuildPath(appRoot, "UniRipper.ps1") & """ remux """ & WScript.Arguments(0) & """"
' Hidden at process creation; -File keeps apostrophes out of PowerShell code.
WScript.Quit shell.Run(command, 0, True)
