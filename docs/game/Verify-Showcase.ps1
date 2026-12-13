param([Parameter(Mandatory=$true)][string]$Folder)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Runtime.WindowsRuntime
Add-Type -AssemblyName System.Drawing
$null=[Windows.Storage.StorageFile,Windows.Storage,ContentType=WindowsRuntime]
$null=[Windows.Media.Editing.MediaClip,Windows.Media.Editing,ContentType=WindowsRuntime]
$null=[Windows.Media.Editing.MediaComposition,Windows.Media.Editing,ContentType=WindowsRuntime]
$null=[Windows.Graphics.Imaging.ImageStream,Windows.Graphics.Imaging,ContentType=WindowsRuntime]
$async=[System.WindowsRuntimeSystemExtensions].GetMethods()|Where-Object {$_.Name -eq 'AsTask' -and $_.IsGenericMethod -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'}|Select-Object -First 1
function Wait-MediaResult($operation,[Type]$type){
    $task=$async.MakeGenericMethod($type).Invoke($null,@($operation))
    if(!$task.Wait(20000)){throw 'Media timeout'}
    $task.Result
}
$dest=New-Item -ItemType Directory -Force (Join-Path $Folder 'Decoded')
foreach($file in Get-ChildItem -LiteralPath $Folder -Filter '*.mp4' -File){
    $item=Wait-MediaResult ([Windows.Storage.StorageFile]::GetFileFromPathAsync($file.FullName)) ([Windows.Storage.StorageFile])
    $clip=Wait-MediaResult ([Windows.Media.Editing.MediaClip]::CreateFromFileAsync($item)) ([Windows.Media.Editing.MediaClip])
    $v=$clip.GetVideoEncodingProperties()
    $seconds=$clip.OriginalDuration.TotalSeconds
    $fps=$v.FrameRate.Numerator/$v.FrameRate.Denominator
    $timeline=New-Object Windows.Media.Editing.MediaComposition
    [System.Collections.Generic.ICollection[Windows.Media.Editing.MediaClip]].GetMethod('Add').Invoke($timeline.Clips,@($clip))
    # Also seek across every edit and through the short occlusion event.
    $times = @(.04,.5,.96)
    if ($file.BaseName -like 'PROJECTLEGION*' -and (Test-Path (Join-Path $Folder 'takes.txt'))) {
        $start = 0
        foreach ($line in Get-Content (Join-Path $Folder 'takes.txt')) {
            if ($line -match '^(\d+)_\w+ frames=(\d+)') {
                $frames = [int]$Matches[2]
                foreach ($sample in 1, [int]($frames / 2), ($frames - 2)) {
                    $times += ($start + $sample) / (30 * $seconds)
                }
                if ($Matches[1] -eq '05') { $times += ($start + 65) / (30 * $seconds) }
                $start += $frames
            }
        }
    }
    $i=0
    $hashes=foreach($fraction in $times){
        $i++
        $at=[TimeSpan]::FromSeconds($seconds*$fraction)
        $frame=Wait-MediaResult ($timeline.GetThumbnailAsync($at,640,360,[Windows.Media.Editing.VideoFramePrecision]::NearestFrame)) ([Windows.Graphics.Imaging.ImageStream])
        $stream=[System.IO.WindowsRuntimeStreamExtensions]::AsStreamForRead($frame)
        $image=[Drawing.Image]::FromStream($stream)
        $name=if($i -le 3){$file.BaseName+'_'+[int](100*$fraction)+'.jpg'}else{'edit_'+($i-3).ToString('D2')+'.jpg'}
        $p=Join-Path $dest.FullName $name
        $image.Save($p,[Drawing.Imaging.ImageFormat]::Jpeg)
        $image.Dispose()
        $stream.Dispose()
        (Get-FileHash $p).Hash
    }
    $unique=($hashes|Sort-Object -Unique).Count
    "$($file.Name) bytes=$($file.Length) codec=$($v.Subtype) size=$($v.Width)x$($v.Height) fps=$fps seconds=$seconds distinct=$unique"
    if($unique -lt 3 -or $v.Subtype -ne 'H264' -or $fps -ne 30 -or $v.Width -ne 1920 -or $v.Height -ne 1080 -or $seconds -gt 60){throw 'Media check failed'}
}
