Set shell = CreateObject("WScript.Shell")
Set files = CreateObject("Scripting.FileSystemObject")
folder = files.GetParentFolderName(WScript.ScriptFullName)
runtime = files.BuildPath(shell.ExpandEnvironmentStrings("%TEMP%"), "the-gangs-music-bot")
If Not files.FolderExists(runtime) Then files.CreateFolder runtime
source = files.BuildPath(folder, "MusicGang.cs")
app = files.BuildPath(runtime, "DuckStudioQuickPlay.exe")
icon = files.BuildPath(folder, "Duck Studio Black.ico")
compiler = shell.ExpandEnvironmentStrings("%WINDIR%") & "\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
rebuild = Not files.FileExists(app)
If Not rebuild Then rebuild = files.GetFile(app).DateLastModified < files.GetFile(source).DateLastModified
If rebuild Then
    command = """" & compiler & """ /nologo /target:winexe /codepage:65001 /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Security.dll /win32icon:""" & icon & """ /out:""" & app & """ """ & source & """"
    If shell.Run(command, 0, True) <> 0 Then
        MsgBox "Could not build Duck Studio.", 16, "Duck Studio"
        WScript.Quit 1
    End If
End If
If WScript.Arguments.Count > 0 Then
    If LCase(WScript.Arguments(0)) = "desktop" Then
        desktopFolder = shell.SpecialFolders("Desktop")
        oldShortcut = files.BuildPath(desktopFolder, "MusicGang - The Gangs.lnk")
        newShortcut = files.BuildPath(desktopFolder, "Duck Studio.lnk")
        If files.FileExists(oldShortcut) And Not files.FileExists(newShortcut) Then files.MoveFile oldShortcut, newShortcut
        Set shortcut = shell.CreateShortcut(newShortcut)
        shortcut.TargetPath = shell.ExpandEnvironmentStrings("%WINDIR%") & "\System32\wscript.exe"
        shortcut.Arguments = """" & WScript.ScriptFullName & """"
        shortcut.WorkingDirectory = folder
        shortcut.Description = "Open Duck Studio"
        shortcut.IconLocation = icon & ",0"
        shortcut.Save
        WScript.Quit
    End If
End If
shell.Run """" & app & """ """ & folder & """", 1, False
