param([Parameter(Mandatory)][string]$Destination)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Windows.Forms,System.Drawing
Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public class CaptureDpi { [DllImport("user32.dll")] public static extern bool SetProcessDPIAware(); }'
[void][CaptureDpi]::SetProcessDPIAware()
$screen=[Windows.Forms.SystemInformation]::VirtualScreen
$desktop=New-Object Drawing.Bitmap $screen.Width,$screen.Height
$graphics=[Drawing.Graphics]::FromImage($desktop)
try {$graphics.CopyFromScreen($screen.Location,[Drawing.Point]::Empty,$screen.Size)} finally {$graphics.Dispose()}
$form=New-Object Windows.Forms.Form
$form.FormBorderStyle='None'
$form.StartPosition='Manual'
$form.Bounds=$screen
$form.BackgroundImage=$desktop
$form.BackgroundImageLayout='None'
$form.Cursor='Cross'
$form.TopMost=$true
$form.KeyPreview=$true
$selection=@{ start=$null; box=[Drawing.Rectangle]::Empty }
$form.Add_KeyDown({param($sender,$e) if($e.KeyCode -eq 'Escape'){ $sender.Close() }})
$form.Add_MouseDown({param($sender,$e) if($e.Button -eq 'Left'){ $selection.start=$e.Location; $sender.Capture=$true }})
$form.Add_MouseMove({param($sender,$e)
 if($null -ne $selection.start){
  $x=[Math]::Min($selection.start.X,$e.X); $y=[Math]::Min($selection.start.Y,$e.Y)
  $selection.box=[Drawing.Rectangle]::Intersect($sender.ClientRectangle,[Drawing.Rectangle]::new($x,$y,[Math]::Abs($selection.start.X-$e.X),[Math]::Abs($selection.start.Y-$e.Y)))
  $sender.Invalidate()
 }
})
$form.Add_Paint({param($sender,$e) if($selection.box.Width -gt 0){$e.Graphics.DrawRectangle([Drawing.Pens]::DeepSkyBlue,$selection.box)}})
$form.Add_MouseUp({param($sender,$e) if($e.Button -eq 'Left' -and $selection.box.Width -gt 0 -and $selection.box.Height -gt 0){$sender.DialogResult='OK'; $sender.Close()}})
try {
 if ($form.ShowDialog() -eq 'OK'){
  $cut=$desktop.Clone($selection.box,[Drawing.Imaging.PixelFormat]::Format32bppArgb)
  try {$cut.Save($Destination,[Drawing.Imaging.ImageFormat]::Png)} finally {$cut.Dispose()}
 }
} finally {$form.Dispose(); $desktop.Dispose()}
