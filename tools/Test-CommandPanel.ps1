param([string]$PreviewPath)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Windows.Forms
$a=[Reflection.Assembly]::LoadFrom((Join-Path $PSScriptRoot '..\src\MechKit\bin\Release\MechKit.dll'))
$addin=[Activator]::CreateInstance($a.GetType('MechKit.MechKitAddin'))
$settings=$a.GetType('MechKit.Core.AddinSettings').GetMethod('Load').Invoke($null,@())
$addin.GetType().GetField('_settings',[Reflection.BindingFlags]'Instance,NonPublic').SetValue($addin,$settings)
$a.GetType('MechKit.Core.IconResources').GetMethod('Extract').Invoke($null,@())
$t=$a.GetType('MechKit.UI.CommandPanel')
$panel=[Activator]::CreateInstance($t,[Reflection.BindingFlags]'Instance,NonPublic',$null,@($addin),$null)
$form=New-Object Windows.Forms.Form
$form.ClientSize=New-Object Drawing.Size 660,900
$form.Controls.Add($panel)
$form.ShowInTaskbar=$false
$form.Opacity=0
try {
 $form.Show()
 $exportType=$a.GetType('MechKit.UI.QuickExportPanel')
 $exportPanel=[Activator]::CreateInstance($exportType,[Reflection.BindingFlags]'Instance,NonPublic',$null,@($addin),$null)
 try {
  if($exportPanel.Controls.Find('exportCurrentPart', $true).Count -ne 1) { throw 'Current-part export button missing' }
  $filters=@($exportPanel.Controls | Where-Object {$_ -is [Windows.Forms.ComboBox]})
  if($filters.Count -ne 2 -or $filters[1].Enabled) { throw 'Two-level filters or initial all-category state incorrect' }
  $filters[0].SelectedIndex=1
  if(-not $filters[1].Enabled) { throw 'Selecting category must enable secondary filter' }
  $filters[1].Text='CNC'
  $filters[0].SelectedIndex=2
  if($filters[1].Text -eq 'CNC') { throw 'Category change kept stale secondary filter' }
  $filters[0].SelectedIndex=0
 } finally { $exportPanel.Dispose() }
 [Windows.Forms.Application]::DoEvents()
 $groups=$panel.Controls[0].GetControlFromPosition(0,0)
 $expectedCount=7 + $a.GetType('MechKit.Core.PartCategory').GetMethod('Load').Invoke($null,@($settings)).Count
 if($groups.Controls.Count -ne $expectedCount) { throw 'Category count' }
 $expectedGroups = [ordered]@{
  '批量处理' = @('预览和导出 BOM', '属性批量写入', '大类管理')
  '实体操作' = @('一键另存为 STP 到桌面', '打开所在文件夹', '另存虚拟装配体')
  '3D打印' = @('一键增大孔径', '一键另存为 STP 到桌面')
  '工程图' = @('板件一键出图', '车铣件出图', '标注助手', '激光切割 DXF', '一键拷贝 p6061', '技术要求')
  '命名工具' = @('下划线转短横线', '撤回命名', '写入当天日期', '写入装配', '写入组件')
 }
 $index=0
 foreach($entry in $expectedGroups.GetEnumerator()) {
  $section=$groups.Controls[$index++]
  if($section.GetControlFromPosition(0,0).Text -cne $entry.Key) { throw "Unexpected group order: $($entry.Key)" }
  $labels=@($section.GetControlFromPosition(0,($section.RowCount-1)).Controls | ForEach-Object {$_.Text})
  if(($labels -join '|') -cne ($entry.Value -join '|')) { throw "Unexpected commands: $($entry.Key)" }
 }
 foreach($section in $groups.Controls) {
  if($section.GetType().Name -eq 'QuickExportPanel') {
   if(@($section.Controls | Where-Object {$_ -is [Windows.Forms.Button]}).Count -ne 3) { throw 'Quick export actions missing' }
   if(@($section.Controls | Where-Object {$_ -is [Windows.Forms.ComboBox]}).Count -ne 1) { throw 'Middle field filter missing' }
   if(@($section.Controls | Where-Object {$_ -is [Windows.Forms.CheckBox]}).Count -ne 2) { throw 'Export options missing' }
   continue
  }
  $grid=$section.GetControlFromPosition(0,($section.RowCount-1))
  if($grid.RowCount -gt 6) { throw 'Too many rows' }
  for($i=0;$i -lt $grid.Controls.Count;$i++) {
   $button=$grid.Controls[$i]
   if($null -eq $button -or $button.BackColor -ne $section.BackColor) { throw 'Position or category background mismatch' }
   if($button.Height -lt 28 -or $button.Width -lt $button.PreferredSize.Width) { throw 'Clipped button' }
  }
 }
 if($groups.Controls[5].GetControlFromPosition(0,1).GetControlFromPosition(0,1).Text -match '材料') { throw 'Material label prefix remains' }
 $printInput=$groups.Controls.Find('printHoleIncrease',$true)[0]
 if($printInput.Value -ne 0.05d) { throw 'Default print hole compensation must be 0.05 mm' }
 $printInput.Value=0.125d
 $t.GetMethod('Rebuild',[Reflection.BindingFlags]'Instance,NonPublic').Invoke($panel,@())
 if($groups.Controls.Count -ne $expectedCount) { throw 'Rebuild duplicated categories' }
 if($groups.Controls.Find('printHoleIncrease',$true)[0].Value -ne 0.125d) { throw 'Rebuild reset custom hole compensation' }
 [Windows.Forms.Application]::DoEvents()
 if($PreviewPath) {
  $bmp=New-Object Drawing.Bitmap $form.Width,$form.Height
  $form.DrawToBitmap($bmp,(New-Object Drawing.Rectangle 0,0,$form.Width,$form.Height))
  $bmp.Save($PreviewPath)
  $bmp.Dispose()
 }
 $form.ClientSize=New-Object Drawing.Size 260,700
 [Windows.Forms.Application]::DoEvents()
 $footer=$panel.Controls[0].GetControlFromPosition(0,1)
 if($footer.Bottom -gt $panel.ClientSize.Height -or $footer.Controls.Count -ne 3) { throw 'Footer clipped' }
 if($groups.Bottom -gt $footer.Top) { throw 'Commands overlap footer' }
 if($footer.Height -lt 30 -or -not $footer.Visible) { throw 'Footer not visible' }
 Write-Host 'Command panel checks passed: four-row positions, category backgrounds, text width, rebuild.'
} finally { $form.Dispose() }
