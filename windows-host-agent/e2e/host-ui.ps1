param([string]$Action, [string]$Arg = "")
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class Cur { [StructLayout(LayoutKind.Sequential)] public struct P { public int X; public int Y; } [DllImport("user32.dll")] public static extern bool GetCursorPos(out P p); }
"@
$root = [System.Windows.Automation.AutomationElement]::RootElement
function Get-HostWindow {
  for ($i = 0; $i -lt 150; $i++) {
    $c = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, "BeamDesk Host")
    $w = $root.FindFirst([System.Windows.Automation.TreeScope]::Children, $c)
    if ($w) { return $w }; Start-Sleep -Milliseconds 200
  }
  throw "host window not found"
}
function Find-Named($w, $name) {
  for ($i = 0; $i -lt 150; $i++) {
    $c = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $name)
    $e = $w.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $c)
    if ($e) { return $e }; Start-Sleep -Milliseconds 200
  }
  throw "element '$name' not found"
}
function Find-Id($w, $id) {
  $c = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
  return $w.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $c)
}
function Invoke-El($e) { $e.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
$w = Get-HostWindow
switch ($Action) {
  "join"   { (Find-Id $w "CodeInput").GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($Arg); Invoke-El (Find-Id $w "JoinButton") }
  "click"  { Invoke-El (Find-Named $w $Arg) }
  "status" { (Find-Id $w "StatusTitle").Current.Name + " | " + (Find-Id $w "StatusDetail").Current.Name }
  "cursor" { $p = New-Object Cur+P; [void][Cur]::GetCursorPos([ref]$p); "$($p.X),$($p.Y)" }
}
