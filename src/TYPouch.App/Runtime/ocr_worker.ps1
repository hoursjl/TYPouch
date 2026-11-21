param([Parameter(Mandatory=$true)][string]$ImageRoot)
# One request per owned process; stdout contains exactly one JSON response.
$ErrorActionPreference = 'Stop'
[Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$stream = $null; $software = $null; $drawing = $null; $phase = 'initialization'
$generated = [Collections.Generic.List[string]]::new()
try {
    Add-Type -AssemblyName System.Runtime.WindowsRuntime
    $null = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType=WindowsRuntime]
    $null = [Windows.Globalization.Language, Windows.Globalization, ContentType=WindowsRuntime]
    $null = [Windows.Storage.StorageFile, Windows.Storage, ContentType=WindowsRuntime]
    $null = [Windows.Storage.Streams.IRandomAccessStreamWithContentType, Windows.Storage.Streams, ContentType=WindowsRuntime]
    $null = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Graphics.Imaging, ContentType=WindowsRuntime]
    $null = [Windows.Graphics.Imaging.SoftwareBitmap, Windows.Graphics.Imaging, ContentType=WindowsRuntime]
    $null = [Windows.Media.Ocr.OcrResult, Windows.Foundation, ContentType=WindowsRuntime]
    $asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.IsGenericMethodDefinition -and $_.GetGenericArguments().Count -eq 1 -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' } | Select-Object -First 1
    function Await([object]$Operation, [Type]$ResultType) {
        $task = $asTask.MakeGenericMethod($ResultType).Invoke($null, @($Operation))
        if (!$task.Wait(15000)) {
            throw [TimeoutException]::new('Owned OCR operation timeout')
        }
        return $task.GetAwaiter().GetResult()
    }
    $phase = 'request'
    $line = [Console]::ReadLine()
    if (!$line -or $line.Length -gt 8192) { throw [ArgumentException]::new('Invalid request') }
    $request = $line | ConvertFrom-Json
    $available = @([Windows.Media.Ocr.OcrEngine]::AvailableRecognizerLanguages)
    if ($request.op -eq 'inventory') {
        $response = [ordered]@{ ok=$true; languages=@($available | ForEach-Object LanguageTag); maxDimension=[Windows.Media.Ocr.OcrEngine]::MaxImageDimension; maxPixels=16000000 }
    } elseif ($request.op -eq 'recognize') {
        $phase = 'language_unavailable'
        $language = if ([string]::IsNullOrWhiteSpace($request.language)) { $preferred = $available | Where-Object { $_.LanguageTag -like 'zh-*' } | Select-Object -First 1; if ($preferred) { $preferred } else { $available | Select-Object -First 1 } } else { $available | Where-Object LanguageTag -eq $request.language | Select-Object -First 1 }
        if (!$language) { throw [InvalidOperationException]::new('Language unavailable') }
        $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage($language)
        if (!$engine) { throw [InvalidOperationException]::new('Language unavailable') }
        $phase = 'image_path'
        $root = [IO.Path]::GetFullPath($ImageRoot).TrimEnd('\','/')
        $path = [string]$request.imagePath
        if ($path -notmatch '^[A-Za-z]:[\\/]' -or $path.StartsWith('\\')) { throw [ArgumentException]::new('Local absolute image required') }
        $path = [IO.Path]::GetFullPath($path)
        if (!$path.StartsWith($root + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw [UnauthorizedAccessException]::new('Image outside owned root') }
        for ($current = $path; ![string]::IsNullOrEmpty($current); $current = [IO.Path]::GetDirectoryName($current)) {
            if (([IO.File]::GetAttributes($current) -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw [UnauthorizedAccessException]::new('Image links are unsupported') }
        }
        $phase = 'image_limit'
        if (([IO.FileInfo]::new($path)).Length -gt 16777216) { throw [ArgumentException]::new('Image file limit exceeded') }
        $phase = 'image_decode'
        $file = Await ([Windows.Storage.StorageFile]::GetFileFromPathAsync($path)) ([Windows.Storage.StorageFile])
        $stream = Await ($file.OpenReadAsync()) ([Windows.Storage.Streams.IRandomAccessStreamWithContentType])
        $decoder = Await ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
        $phase = 'image_limit'
        $maximum = [Windows.Media.Ocr.OcrEngine]::MaxImageDimension
        if ($decoder.PixelWidth -gt $maximum -or $decoder.PixelHeight -gt $maximum -or [long]$decoder.PixelWidth * $decoder.PixelHeight -gt 16000000) { throw [ArgumentException]::new('Image pixel limit exceeded') }
        $phase = 'recognition'
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $script:recognitionCount = 0
        function Read-OcrImage([string]$Candidate, [double]$Scale, [int]$Padding, [int]$OriginX=0, [int]$OriginY=0) {
            $candidateStream = $null; $candidateBitmap = $null
            try {
                $candidateFile = Await ([Windows.Storage.StorageFile]::GetFileFromPathAsync($Candidate)) ([Windows.Storage.StorageFile])
                $candidateStream = Await ($candidateFile.OpenReadAsync()) ([Windows.Storage.Streams.IRandomAccessStreamWithContentType])
                $candidateDecoder = Await ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($candidateStream)) ([Windows.Graphics.Imaging.BitmapDecoder])
                $candidateBitmap = Await ($candidateDecoder.GetSoftwareBitmapAsync([Windows.Graphics.Imaging.BitmapPixelFormat]::Bgra8, [Windows.Graphics.Imaging.BitmapAlphaMode]::Premultiplied)) ([Windows.Graphics.Imaging.SoftwareBitmap])
                $script:recognitionCount++
                $recognized = Await ($engine.RecognizeAsync($candidateBitmap)) ([Windows.Media.Ocr.OcrResult])
                return [pscustomobject]@{ text=[string]$recognized.Text; lines=@($recognized.Lines | ForEach-Object {
                    [pscustomobject]@{ text=$_.Text; words=@($_.Words | ForEach-Object {
                        [pscustomobject]@{ text=$_.Text; x=($_.BoundingRect.X-$Padding)/$Scale+$OriginX; y=($_.BoundingRect.Y-$Padding)/$Scale+$OriginY; width=$_.BoundingRect.Width/$Scale; height=$_.BoundingRect.Height/$Scale }
                    }) }
                }) }
            } finally { if ($candidateBitmap) { $candidateBitmap.Dispose() }; if ($candidateStream) { $candidateStream.Dispose() } }
        }
        function Render-OcrImage([int]$Scale, [Drawing.Rectangle]$Bounds) {
            $width = $Bounds.Width*$Scale+32; $height = $Bounds.Height*$Scale+32
            if ($width -gt $maximum -or $height -gt $maximum -or [long]$width*$height -gt 16000000) { return $null }
            $bitmap = [Drawing.Bitmap]::new($width,$height,[Drawing.Imaging.PixelFormat]::Format32bppArgb)
            $graphics = [Drawing.Graphics]::FromImage($bitmap)
            try {
                $graphics.Clear($drawing.GetPixel(0,0))
                $graphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                $graphics.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
                $graphics.DrawImage($drawing,[Drawing.Rectangle]::new(16,16,$Bounds.Width*$Scale,$Bounds.Height*$Scale),$Bounds,[Drawing.GraphicsUnit]::Pixel)
                $prepared = [IO.Path]::Combine($root,'prepared-'+[Guid]::NewGuid().ToString('N')+'.png')
                $generated.Add($prepared); $bitmap.Save($prepared,[Drawing.Imaging.ImageFormat]::Png)
                return $prepared
            } finally { $graphics.Dispose(); $bitmap.Dispose() }
        }
        $small = [long]$decoder.PixelWidth*$decoder.PixelHeight -le 1000000 -and $decoder.PixelWidth -le 2048 -and $decoder.PixelHeight -le 2048
        $scale = 1; $padding = 0
        if ($small) {
            Add-Type -AssemblyName System.Drawing
            $drawing = [Drawing.Bitmap]::new($path)
            $bounds = [Drawing.Rectangle]::new(0,0,$drawing.Width,$drawing.Height)
            $prepared = Render-OcrImage 1 $bounds
            if ($prepared) { $result = Read-OcrImage $prepared 1 16; $padding = 16 }
            else { $result = Read-OcrImage $path 1 0 }
        } else { $result = Read-OcrImage $path 1 0 }
        $initialText = $result.text
        $words = @($result.lines | ForEach-Object { $_.words })
        $heights = @($words | Where-Object { $_.height -gt 0 } | ForEach-Object height | Sort-Object)
        $smallText = $heights.Count -gt 0 -and $heights[[int][Math]::Floor($heights.Count/2)] -lt 14
        $letters = [regex]::Matches($result.text,'\p{L}').Count
        $latinLetters = [regex]::Matches($result.text,'[A-Za-z]').Count
        # Preserve already readable Latin strokes and punctuation at their original raster size.
        $latinPredominant = $letters -gt 0 -and $latinLetters -gt $letters/2
        if ($small -and (($words.Count -gt 1 -and $smallText -and !$latinPredominant) -or [string]::IsNullOrWhiteSpace($result.text))) {
            $prepared = Render-OcrImage 2 $bounds
            if ($prepared) {
                $larger = Read-OcrImage $prepared 2 16
                if (![string]::IsNullOrWhiteSpace($larger.text)) { $result = $larger; $scale = 2; $padding = 16 }
            }
            if ([string]::IsNullOrWhiteSpace($result.text)) {
                $prepared = Render-OcrImage 3 $bounds
                if ($prepared) {
                    $larger = Read-OcrImage $prepared 3 16
                    if (![string]::IsNullOrWhiteSpace($larger.text)) { $result = $larger; $scale = 3; $padding = 16 }
                }
            }
        }
        if ($drawing) {
            # A missed glyph is not whitespace; inspect the gap instead of inventing a space.
            $background = $drawing.GetPixel(0,0)
            $backgroundLuma = ($background.R*299+$background.G*587+$background.B*114)/1000
            $inspected = 0
            foreach ($entry in $result.lines) {
                $previous = $null
                foreach ($word in $entry.words) {
                    $ink = $false
                    if ($previous -and $inspected -lt 20000) {
                        $left = [Math]::Max(0,[int][Math]::Ceiling($previous.x+$previous.width)+1)
                        $right = [Math]::Min($drawing.Width-1,[int][Math]::Floor($word.x)-1)
                        $top = [Math]::Max(0,[int][Math]::Floor([Math]::Min($previous.y,$word.y)))
                        $bottom = [Math]::Min($drawing.Height-1,[int][Math]::Ceiling([Math]::Max($previous.y+$previous.height,$word.y+$word.height)))
                        for ($x=$left; $x -le $right -and !$ink -and $inspected -lt 20000; $x++) {
                            for ($y=$top; $y -le $bottom -and $inspected -lt 20000; $y++) {
                                $pixel=$drawing.GetPixel($x,$y); $inspected++
                                $luma=($pixel.R*299+$pixel.G*587+$pixel.B*114)/1000
                                if ([Math]::Abs($luma-$backgroundLuma) -gt 30) { $ink=$true; break }
                            }
                        }
                    }
                    $word | Add-Member -NotePropertyName gapHasInk -NotePropertyValue $ink
                    $previous = $word
                }
            }
        }
        $response = [ordered]@{ ok=$true; language=$engine.RecognizerLanguage.LanguageTag; text=$result.text; lines=@($result.lines); initialText=$initialText; preprocessing=@{scale=$scale;padding=$padding;recognitions=$script:recognitionCount}; elapsedMs=$clock.ElapsedMilliseconds }
    } else { throw [ArgumentException]::new('Unknown request') }
    [Console]::WriteLine(($response | ConvertTo-Json -Depth 9 -Compress))
    exit 0
} catch {
    $failure = $_.Exception
    for ($depth = 0; $failure.InnerException -and $depth -lt 10; $depth++) { $failure = $failure.InnerException }
    if ($failure -is [TimeoutException]) { $phase = 'timeout' }
    $response = [ordered]@{ ok=$false; error=[ordered]@{ kind=$phase; code=('0x{0:X8}' -f $failure.HResult) } }
    [Console]::WriteLine(($response | ConvertTo-Json -Depth 4 -Compress))
    exit 1
} finally {
    if ($software) { $software.Dispose() }; if ($stream) { $stream.Dispose() }; if ($drawing) { $drawing.Dispose() }
    foreach ($prepared in $generated) { try { if ([IO.File]::Exists($prepared)) { [IO.File]::Delete($prepared) } } catch { } }
}
