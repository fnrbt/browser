/// Low-latency live H.264 Annex-B, VP8, and VP9 video encoder/decoder backed by
/// persistent ffmpeg stdio pipelines (zero-frame-lag AVI/IVF framing, no guessed C ABIs).
module Platform.LiveVideoCodec

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open Rbt.Renderer

// ============================================================================
// Public types
// ============================================================================

type VideoCodec =
    | H264
    | VP8
    | VP9

/// Probe whether a native libvpx shared library is loadable on this host.
/// Codec encoding/decoding currently runs via persistent ffmpeg pipes to avoid
/// ABI mismatches across libvpx soname versions.
let private libvpxProbeResult =
    lazy (
        let candidates = [ "libvpx.so.9"; "libvpx.so.8"; "libvpx.so.7"; "libvpx.so" ]
        candidates
        |> List.tryPick (fun name ->
            let mutable handle = 0n
            if NativeLibrary.TryLoad(name, &handle) then
                try
                    let mutable fn = 0n
                    if NativeLibrary.TryGetExport(handle, "vpx_codec_version", &fn) then Some name
                    else None
                finally
                    NativeLibrary.Free(handle)
            else None))

let hasNativeLibvpx () : bool = libvpxProbeResult.Value.IsSome
let nativeLibvpxLibrary () : string option = libvpxProbeResult.Value

// ============================================================================
// Stream I/O helpers
// ============================================================================

module private PipeIo =
    let findFfmpeg () : string =
        let path = Environment.GetEnvironmentVariable("PATH")
        if String.IsNullOrEmpty(path) then "ffmpeg"
        else
            path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            |> Array.tryPick (fun dir ->
                let candidate = Path.Combine(dir, "ffmpeg")
                if File.Exists(candidate) then Some candidate else None)
            |> Option.defaultValue "ffmpeg"

    let startProcess (args: string list) : Process =
        let exe = findFfmpeg ()
        let psi = ProcessStartInfo(exe)
        psi.UseShellExecute <- false
        psi.RedirectStandardInput <- true
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        psi.Environment.Remove("FFREPORT") |> ignore
        for a in args do
            psi.ArgumentList.Add(a)
        let proc = Process.Start(psi)
        // Drain stderr asynchronously so ffmpeg never blocks on a full stderr pipe.
        proc.ErrorDataReceived.Add(fun ev ->
            if not (String.IsNullOrWhiteSpace(ev.Data)) then
                eprintfn "[LiveVideoCodec/ffmpeg] %s" ev.Data)
        proc.BeginErrorReadLine()
        proc

    let stopProcess (proc: Process option) =
        match proc with
        | None -> ()
        | Some p ->
            try
                if not p.HasExited then p.Kill()
            with _ -> ()
            try p.WaitForExit(500) |> ignore with _ -> ()
            try p.Dispose() with _ -> ()

    let readExact (stream: Stream) (buf: byte[]) (offset: int) (count: int) : bool =
        let mutable total = 0
        let mutable ok = true
        while ok && total < count do
            let n = stream.Read(buf, offset + total, count - total)
            if n <= 0 then ok <- false
            else total <- total + n
        ok

    let readExactAlloc (stream: Stream) (count: int) : byte[] option =
        let buf = Array.zeroCreate<byte> count
        if readExact stream buf 0 count then Some buf else None

// ============================================================================
// Bitstream parsers (H.264 Annex-B NAL / SPS, VP8 frame header)
// ============================================================================

module Bitstream =
    /// Split an H.264 Annex-B buffer into individual NAL unit payloads (without start codes).
    let splitAnnexBNals (data: byte[]) : byte[][] =
        if isNull data || data.Length < 4 then [||]
        else
            let starts = ResizeArray<int * int>() // (startCodeOffset, payloadOffset)
            let mutable i = 0
            while i <= data.Length - 3 do
                if data.[i] = 0uy && data.[i + 1] = 0uy then
                    if i <= data.Length - 4 && data.[i + 2] = 0uy && data.[i + 3] = 1uy then
                        starts.Add(i, i + 4)
                        i <- i + 4
                    elif data.[i + 2] = 1uy then
                        starts.Add(i, i + 3)
                        i <- i + 3
                    else
                        i <- i + 1
                else
                    i <- i + 1
            if starts.Count = 0 then [||]
            else
                let result = Array.zeroCreate<byte[]> starts.Count
                for idx = 0 to starts.Count - 1 do
                    let _, pStart = starts.[idx]
                    let pEnd =
                        if idx + 1 < starts.Count then fst starts.[idx + 1]
                        else data.Length
                    let len = max 0 (pEnd - pStart)
                    let nal = Array.zeroCreate<byte> len
                    if len > 0 then Buffer.BlockCopy(data, pStart, nal, 0, len)
                    result.[idx] <- nal
                result

    let h264NalType (nal: byte[]) : int =
        if isNull nal || nal.Length = 0 then -1
        else int (nal.[0] &&& 0x1Fuy)

    let isH264Keyframe (annexB: byte[]) : bool =
        splitAnnexBNals annexB |> Array.exists (fun n -> h264NalType n = 5)

    let wrapAnnexBNals (nals: byte[] seq) : byte[] =
        use ms = new MemoryStream()
        for nal in nals do
            if not (isNull nal) && nal.Length > 0 then
                ms.WriteByte(0uy)
                ms.WriteByte(0uy)
                ms.WriteByte(0uy)
                ms.WriteByte(1uy)
                ms.Write(nal, 0, nal.Length)
        ms.ToArray()

    /// Remove H.264 RBSP emulation prevention bytes (00 00 03 -> 00 00).
    let private rbspFromNal (nal: byte[]) : byte[] =
        let out = ResizeArray<byte>(nal.Length)
        let mutable i = 1 // skip NAL header byte
        let mutable zeros = 0
        while i < nal.Length do
            let b = nal.[i]
            if zeros >= 2 && b = 3uy then
                zeros <- 0
            else
                out.Add(b)
                zeros <- if b = 0uy then zeros + 1 else 0
            i <- i + 1
        out.ToArray()

    type private BitReader(data: byte[]) =
        let mutable bitPos = 0
        member _.ReadBit() : int =
            let byteIdx = bitPos >>> 3
            if byteIdx >= data.Length then raise (EndOfStreamException())
            let shift = 7 - (bitPos &&& 7)
            bitPos <- bitPos + 1
            (int data.[byteIdx] >>> shift) &&& 1
        member self.ReadBits(count: int) : int =
            let mutable v = 0
            for _ = 1 to count do
                v <- (v <<< 1) ||| self.ReadBit()
            v
        member self.ReadUE() : int =
            let mutable leadingZeros = 0
            while self.ReadBit() = 0 do
                leadingZeros <- leadingZeros + 1
                if leadingZeros > 31 then raise (FormatException("Invalid Exp-Golomb"))
            if leadingZeros = 0 then 0
            else (1 <<< leadingZeros) - 1 + self.ReadBits(leadingZeros)
        member self.ReadSE() : int =
            let code = self.ReadUE()
            if (code &&& 1) = 1 then (code + 1) >>> 1 else -(code >>> 1)

    let private skipScalingList (br: BitReader) (size: int) =
        let mutable lastScale = 8
        let mutable nextScale = 8
        for _ = 0 to size - 1 do
            if nextScale <> 0 then
                let delta = br.ReadSE()
                nextScale <- (lastScale + delta + 256) % 256
            lastScale <- if nextScale = 0 then lastScale else nextScale

    /// Parse exact coded/cropped (width, height) from an H.264 SPS NAL unit (type 7).
    let parseSpsDimensions (spsNal: byte[]) : (int * int) option =
        if h264NalType spsNal <> 7 || spsNal.Length < 4 then None
        else
            try
                let rbsp = rbspFromNal spsNal
                let br = BitReader(rbsp)
                let profileIdc = br.ReadBits(8)
                let _constraints = br.ReadBits(8)
                let _levelIdc = br.ReadBits(8)
                let _spsId = br.ReadUE()
                match profileIdc with
                | 100 | 110 | 122 | 244 | 44 | 83 | 86 | 118 | 128 | 138 | 139 | 134 ->
                    let chromaFormatIdc = br.ReadUE()
                    if chromaFormatIdc = 3 then br.ReadBit() |> ignore
                    let _bitDepthLuma = br.ReadUE()
                    let _bitDepthChroma = br.ReadUE()
                    let _qpprime = br.ReadBit()
                    let seqScalingPresent = br.ReadBit()
                    if seqScalingPresent = 1 then
                        let count = if chromaFormatIdc <> 3 then 8 else 12
                        for i = 0 to count - 1 do
                            if br.ReadBit() = 1 then
                                skipScalingList br (if i < 6 then 16 else 64)
                | _ -> ()
                let _log2MaxFrameNum = br.ReadUE()
                let picOrderCntType = br.ReadUE()
                if picOrderCntType = 0 then
                    let _log2MaxPocLsb = br.ReadUE()
                    ()
                elif picOrderCntType = 1 then
                    br.ReadBit() |> ignore
                    br.ReadSE() |> ignore
                    br.ReadSE() |> ignore
                    let numRefFramesInPoc = br.ReadUE()
                    for _ = 0 to numRefFramesInPoc - 1 do
                        br.ReadSE() |> ignore
                let _maxNumRefFrames = br.ReadUE()
                let _gapsAllowed = br.ReadBit()
                let picWidthInMbsMinus1 = br.ReadUE()
                let picHeightInMapUnitsMinus1 = br.ReadUE()
                let frameMbsOnlyFlag = br.ReadBit()
                if frameMbsOnlyFlag = 0 then
                    br.ReadBit() |> ignore // mb_adaptive_frame_field_flag
                let _direct8x8 = br.ReadBit()
                let croppingFlag = br.ReadBit()
                let mutable cropL, cropR, cropT, cropB = 0, 0, 0, 0
                if croppingFlag = 1 then
                    cropL <- br.ReadUE()
                    cropR <- br.ReadUE()
                    cropT <- br.ReadUE()
                    cropB <- br.ReadUE()
                let rawW = (picWidthInMbsMinus1 + 1) * 16
                let rawH = (2 - frameMbsOnlyFlag) * (picHeightInMapUnitsMinus1 + 1) * 16
                let w = rawW - (cropL + cropR) * 2
                let h = rawH - (cropT + cropB) * (2 * (2 - frameMbsOnlyFlag))
                if w > 0 && h > 0 && w <= 8192 && h <= 8192 then Some (w, h) else None
            with _ ->
                None

    let isVp8Keyframe (frame: byte[]) : bool =
        not (isNull frame) && frame.Length >= 10 && (frame.[0] &&& 1uy) = 0uy

    let parseVp8KeyframeDimensions (frame: byte[]) : (int * int) option =
        if not (isVp8Keyframe frame) then None
        elif frame.[3] <> 0x9Duy || frame.[4] <> 0x01uy || frame.[5] <> 0x2Auy then None
        else
            let w = (int frame.[6] ||| (int frame.[7] <<< 8)) &&& 0x3FFF
            let h = (int frame.[8] ||| (int frame.[9] <<< 8)) &&& 0x3FFF
            if w > 0 && h > 0 && w <= 8192 && h <= 8192 then Some (w, h) else None

    /// Parse VP9 uncompressed header to detect keyframes (VP9 spec §6.2).
    let isVp9Keyframe (frame: byte[]) : bool =
        if isNull frame || frame.Length < 3 then false
        else
            try
                let br = BitReader(frame)
                let frameMarker = br.ReadBits(2)
                if frameMarker <> 2 then false
                else
                    let profileLow = br.ReadBit()
                    let profileHigh = br.ReadBit()
                    let profile = (profileHigh <<< 1) ||| profileLow
                    if profile = 3 then br.ReadBit() |> ignore // reserved_zero
                    let showExisting = br.ReadBit()
                    if showExisting = 1 then false
                    else br.ReadBit() = 0 // frame_type == 0 means KEY_FRAME
            with _ -> false

    /// Parse exact (width, height) from a VP9 keyframe uncompressed header (VP9 spec §6.2).
    let parseVp9KeyframeDimensions (frame: byte[]) : (int * int) option =
        if isNull frame || frame.Length < 10 then None
        else
            try
                let br = BitReader(frame)
                let frameMarker = br.ReadBits(2)
                if frameMarker <> 2 then None
                else
                    let profileLow = br.ReadBit()
                    let profileHigh = br.ReadBit()
                    let profile = (profileHigh <<< 1) ||| profileLow
                    if profile = 3 then br.ReadBit() |> ignore
                    let showExisting = br.ReadBit()
                    if showExisting = 1 then None
                    else
                        let frameType = br.ReadBit()
                        let _showFrame = br.ReadBit()
                        let _errorResilient = br.ReadBit()
                        if frameType <> 0 then None
                        else
                            let s0 = br.ReadBits(8)
                            let s1 = br.ReadBits(8)
                            let s2 = br.ReadBits(8)
                            if s0 <> 0x49 || s1 <> 0x83 || s2 <> 0x42 then None
                            else
                                if profile >= 2 then br.ReadBit() |> ignore // ten_or_twelve_bit
                                let colorSpace = br.ReadBits(3)
                                if colorSpace <> 7 then // != CS_RGB
                                    br.ReadBit() |> ignore // color_range
                                    if profile = 1 || profile = 3 then
                                        br.ReadBit() |> ignore // subsampling_x
                                        br.ReadBit() |> ignore // subsampling_y
                                        br.ReadBit() |> ignore // reserved_zero
                                else
                                    if profile = 1 || profile = 3 then
                                        br.ReadBit() |> ignore // reserved_zero
                                let w = br.ReadBits(16) + 1
                                let h = br.ReadBits(16) + 1
                                if w > 0 && h > 0 && w <= 8192 && h <= 8192 then Some (w, h) else None
            with _ -> None

// ============================================================================
// Minimal streaming container headers (AVI for H.264 Annex-B, IVF for VP8)
// ============================================================================

module private Container =
    let private writeFourCC (ms: MemoryStream) (s: string) =
        ms.WriteByte(byte s.[0])
        ms.WriteByte(byte s.[1])
        ms.WriteByte(byte s.[2])
        ms.WriteByte(byte s.[3])

    let private writeU32 (ms: MemoryStream) (v: uint32) =
        let buf = Array.zeroCreate<byte> 4
        Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(buf, 0, v)
        ms.Write(buf, 0, 4)

    let private writeU16 (ms: MemoryStream) (v: uint16) =
        let buf = Array.zeroCreate<byte> 2
        Rbt.Stdlib.BitConverter.WriteUInt16LittleEndian(buf, 0, v)
        ms.Write(buf, 0, 2)

    let private writeI16 (ms: MemoryStream) (v: int16) =
        let buf = Array.zeroCreate<byte> 2
        Rbt.Stdlib.BitConverter.WriteInt16LittleEndian(buf, 0, v)
        ms.Write(buf, 0, 2)

    /// Minimal 220-byte streaming AVI header declaring an H.264 Annex-B video stream.
    let makeAviH264Header (width: int) (height: int) (fps: int) : byte[] =
        use ms = new MemoryStream(256)
        let fpsSafe = max 1 fps
        // avih (56 bytes)
        use avih = new MemoryStream(56)
        writeU32 avih (uint32 (1_000_000 / fpsSafe)) // dwMicroSecPerFrame
        writeU32 avih 0u
        writeU32 avih 0u
        writeU32 avih 0x10u // AVIF_HASINDEX
        writeU32 avih 0u
        writeU32 avih 0u
        writeU32 avih 1u // dwStreams
        writeU32 avih 0u
        writeU32 avih (uint32 width)
        writeU32 avih (uint32 height)
        for _ = 1 to 4 do writeU32 avih 0u
        let avihBytes = avih.ToArray()

        // strh (56 bytes)
        use strh = new MemoryStream(56)
        writeFourCC strh "vids"
        writeFourCC strh "H264"
        writeU32 strh 0u
        writeU16 strh 0us
        writeU16 strh 0us
        writeU32 strh 0u
        writeU32 strh 1u // dwScale
        writeU32 strh (uint32 fpsSafe) // dwRate
        writeU32 strh 0u
        writeU32 strh 0u
        writeU32 strh 0u
        writeU32 strh 0u
        writeU32 strh 0u
        writeI16 strh 0s
        writeI16 strh 0s
        writeI16 strh (int16 width)
        writeI16 strh (int16 height)
        let strhBytes = strh.ToArray()

        // strf BITMAPINFOHEADER (40 bytes)
        use strf = new MemoryStream(40)
        writeU32 strf 40u
        writeU32 strf (uint32 width)
        writeU32 strf (uint32 height)
        writeU16 strf 1us
        writeU16 strf 24us
        writeFourCC strf "H264"
        writeU32 strf (uint32 (width * height * 3))
        for _ = 1 to 4 do writeU32 strf 0u
        let strfBytes = strf.ToArray()

        let strlBodyLen = 4 + 8 + strhBytes.Length + 8 + strfBytes.Length
        let hdrlBodyLen = 4 + 8 + avihBytes.Length + 8 + strlBodyLen

        writeFourCC ms "RIFF"
        writeU32 ms 0xFFFFFFFFu
        writeFourCC ms "AVI "
        writeFourCC ms "LIST"
        writeU32 ms (uint32 hdrlBodyLen)
        writeFourCC ms "hdrl"
        writeFourCC ms "avih"
        writeU32 ms (uint32 avihBytes.Length)
        ms.Write(avihBytes, 0, avihBytes.Length)
        writeFourCC ms "LIST"
        writeU32 ms (uint32 strlBodyLen)
        writeFourCC ms "strl"
        writeFourCC ms "strh"
        writeU32 ms (uint32 strhBytes.Length)
        ms.Write(strhBytes, 0, strhBytes.Length)
        writeFourCC ms "strf"
        writeU32 ms (uint32 strfBytes.Length)
        ms.Write(strfBytes, 0, strfBytes.Length)
        writeFourCC ms "LIST"
        writeU32 ms 0xFFFFFFFFu
        writeFourCC ms "movi"
        ms.ToArray()

    let wrapAviChunk (payload: byte[]) : byte[] =
        let pad = payload.Length &&& 1
        let out = Array.zeroCreate<byte> (8 + payload.Length + pad)
        out.[0] <- byte '0'
        out.[1] <- byte '0'
        out.[2] <- byte 'd'
        out.[3] <- byte 'c'
        Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(out, 4, uint32 payload.Length)
        Buffer.BlockCopy(payload, 0, out, 8, payload.Length)
        out

    /// Advance stream to just past the 4-byte "movi" marker in an AVI stream.
    let readAviToMovi (stream: Stream) : bool =
        let one = Array.zeroCreate<byte> 1
        let mutable state = 0
        let mutable ok = true
        while ok && state < 4 do
            let n = stream.Read(one, 0, 1)
            if n <= 0 then ok <- false
            else
                let b = one.[0]
                state <-
                    match state, char b with
                    | 0, 'm' -> 1
                    | 1, 'o' -> 2
                    | 2, 'v' -> 3
                    | 3, 'i' -> 4
                    | _, 'm' -> 1
                    | _ -> 0
        state = 4

    let readAviVideoFrame (stream: Stream) : byte[] option =
        let hdr = Array.zeroCreate<byte> 8
        let pad = Array.zeroCreate<byte> 1
        let mutable found = None
        let mutable more = true
        while more && found.IsNone do
            if not (PipeIo.readExact stream hdr 0 8) then
                more <- false
            else
                let isList =
                    hdr.[0] = byte 'L' && hdr.[1] = byte 'I' && hdr.[2] = byte 'S' && hdr.[3] = byte 'T'
                if isList then
                    let skip4 = Array.zeroCreate<byte> 4
                    if not (PipeIo.readExact stream skip4 0 4) then more <- false
                else
                    let size = Rbt.Stdlib.BitConverter.ReadUInt32LittleEndian(hdr, 4)
                    let payload = Array.zeroCreate<byte> (int size)
                    if not (PipeIo.readExact stream payload 0 payload.Length) then
                        more <- false
                    else
                        if (int size &&& 1) <> 0 then
                            PipeIo.readExact stream pad 0 1 |> ignore
                        let is00dc =
                            hdr.[0] = byte '0' && hdr.[1] = byte '0' && hdr.[2] = byte 'd' && hdr.[3] = byte 'c'
                        if is00dc then
                            found <- Some payload
        found

    /// 32-byte IVF header for VP8 or VP9 (e.g. fourcc = "VP80" or "VP90").
    let makeIvfHeaderForCodec (fourcc: string) (width: int) (height: int) (fps: int) : byte[] =
        let hdr = Array.zeroCreate<byte> 32
        hdr.[0] <- byte 'D'; hdr.[1] <- byte 'K'; hdr.[2] <- byte 'I'; hdr.[3] <- byte 'F'
        Rbt.Stdlib.BitConverter.WriteUInt16LittleEndian(hdr, 4, 0us)  // version
        Rbt.Stdlib.BitConverter.WriteUInt16LittleEndian(hdr, 6, 32us) // header length
        hdr.[8] <- byte fourcc.[0]; hdr.[9] <- byte fourcc.[1]; hdr.[10] <- byte fourcc.[2]; hdr.[11] <- byte fourcc.[3]
        Rbt.Stdlib.BitConverter.WriteUInt16LittleEndian(hdr, 12, uint16 width)
        Rbt.Stdlib.BitConverter.WriteUInt16LittleEndian(hdr, 14, uint16 height)
        Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(hdr, 16, uint32 (max 1 fps))
        Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(hdr, 20, 1u)
        Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(hdr, 24, 0u)
        hdr

    /// 32-byte IVF header for VP8.
    let makeIvfHeader (width: int) (height: int) (fps: int) : byte[] =
        makeIvfHeaderForCodec "VP80" width height fps

    let wrapIvfFrame (frameIndex: int64) (payload: byte[]) : byte[] =
        let out = Array.zeroCreate<byte> (12 + payload.Length)
        Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(out, 0, uint32 payload.Length)
        Rbt.Stdlib.BitConverter.WriteUInt64LittleEndian(out, 4, uint64 frameIndex)
        Buffer.BlockCopy(payload, 0, out, 12, payload.Length)
        out

    let readIvfFrame (stream: Stream) : byte[] option =
        let fhdr = Array.zeroCreate<byte> 12
        if not (PipeIo.readExact stream fhdr 0 12) then None
        else
            let size = Rbt.Stdlib.BitConverter.ReadUInt32LittleEndian(fhdr, 0)
            PipeIo.readExactAlloc stream (int size)

// ============================================================================
// LiveVideoDecoder
// ============================================================================

/// Low-latency live decoder turning raw H.264 Annex-B or VP8 frames into BGRA Framebuffers.
type LiveVideoDecoder(codec: VideoCodec) =
    let sync = obj()
    let mutable disposed = false
    let mutable proc: Process option = None
    let mutable width = 0
    let mutable height = 0
    let mutable frameIndex = 0L
    let mutable needsKeyframe = true
    let mutable framesDecoded = 0L
    let mutable framesDropped = 0L

    // H.264 out-of-band / cached parameter sets
    let mutable cachedSps: byte[] option = None
    let mutable cachedPps: byte[] option = None
    let mutable cachedSpsDims: (int * int) option = None

    let closePipe () =
        PipeIo.stopProcess proc
        proc <- None
        frameIndex <- 0L

    let startPipe (w: int) (h: int) =
        closePipe ()
        let fmt = match codec with H264 -> "avi" | VP8 | VP9 -> "ivf"
        let args = [
            "-loglevel"; "error"
            "-fflags"; "+nobuffer"
            "-flags"; "low_delay"
            "-probesize"; "32"
            "-analyzeduration"; "0"
            "-nofind_stream_info"
            "-f"; fmt
            "-r"; "30"
            "-i"; "pipe:0"
            "-threads"; "1"
            "-f"; "rawvideo"
            "-pix_fmt"; "bgra"
            "-fflags"; "+flush_packets"
            "-flush_packets"; "1"
            "-avioflags"; "direct"
            "pipe:1"
        ]
        let p = PipeIo.startProcess args
        let hdr =
            match codec with
            | H264 -> Container.makeAviH264Header w h 30
            | VP8 -> Container.makeIvfHeaderForCodec "VP80" w h 30
            | VP9 -> Container.makeIvfHeaderForCodec "VP90" w h 30
        p.StandardInput.BaseStream.Write(hdr, 0, hdr.Length)
        p.StandardInput.BaseStream.Flush()
        proc <- Some p
        width <- w
        height <- h

    let bytesToFramebuffer (rawBgra: byte[]) (w: int) (h: int) : Framebuffer =
        let pixels = GC.AllocateUninitializedArray<uint32>(w * h)
        let dstBytes = MemoryMarshal.AsBytes<uint32>(pixels.AsSpan())
        rawBgra.AsSpan(0, w * h * 4).CopyTo(dstBytes)
        Framebuffer.ofArray pixels w h

    let prepareH264Frame (data: byte[]) : (byte[] * bool * (int * int) option) =
        let nals = Bitstream.splitAnnexBNals data
        let mutable hasIdr = false
        let mutable hasSps = false
        let mutable hasPps = false
        for nal in nals do
            match Bitstream.h264NalType nal with
            | 7 ->
                hasSps <- true
                cachedSps <- Some nal
                cachedSpsDims <- Bitstream.parseSpsDimensions nal
            | 8 ->
                hasPps <- true
                cachedPps <- Some nal
            | 5 ->
                hasIdr <- true
            | _ -> ()

        if hasIdr && (not hasSps || not hasPps) then
            // Prepend cached SPS/PPS if the IDR arrived without inline parameter sets.
            let combined = ResizeArray<byte[]>()
            if not hasSps then cachedSps |> Option.iter combined.Add
            if not hasPps then cachedPps |> Option.iter combined.Add
            for n in nals do combined.Add(n)
            Bitstream.wrapAnnexBNals combined, true, cachedSpsDims
        else
            data, hasIdr, cachedSpsDims

    let decodeWithPipe (targetW: int) (targetH: int) (isKey: bool) (wrapPacket: int64 -> byte[]) : Framebuffer option =
        if targetW <= 0 || targetH <= 0 then
            framesDropped <- framesDropped + 1L
            needsKeyframe <- true
            None
        elif (proc.IsNone || targetW <> width || targetH <> height) && not isKey then
            needsKeyframe <- true
            framesDropped <- framesDropped + 1L
            None
        else
            try
                if proc.IsNone || targetW <> width || targetH <> height then
                    startPipe targetW targetH
                let pkt = wrapPacket frameIndex
                let p = proc.Value
                p.StandardInput.BaseStream.Write(pkt, 0, pkt.Length)
                p.StandardInput.BaseStream.Flush()
                let rawLen = targetW * targetH * 4
                match PipeIo.readExactAlloc p.StandardOutput.BaseStream rawLen with
                | Some raw ->
                    needsKeyframe <- false
                    framesDecoded <- framesDecoded + 1L
                    frameIndex <- frameIndex + 1L
                    Some (bytesToFramebuffer raw targetW targetH)
                | None ->
                    closePipe ()
                    needsKeyframe <- true
                    framesDropped <- framesDropped + 1L
                    None
            with _ ->
                closePipe ()
                needsKeyframe <- true
                framesDropped <- framesDropped + 1L
                None

    member _.Codec = codec
    member _.NeedsKeyframe = lock sync (fun () -> needsKeyframe)
    member _.Width = lock sync (fun () -> width)
    member _.Height = lock sync (fun () -> height)
    member _.FramesDecoded = lock sync (fun () -> framesDecoded)
    member _.FramesDropped = lock sync (fun () -> framesDropped)

    member _.Reset() =
        lock sync (fun () ->
            closePipe ()
            width <- 0
            height <- 0
            needsKeyframe <- true)

    /// Decode a single compressed frame (H.264 Annex-B or raw VP8) into a BGRA Framebuffer.
    member _.Decode(frameBytes: byte[]) : Framebuffer option =
        if isNull frameBytes || frameBytes.Length = 0 then None
        else
            lock sync (fun () ->
                if disposed then None
                else
                    match codec with
                    | H264 ->
                        let payload, isKey, dimsOpt = prepareH264Frame frameBytes
                        let hasSpsPps = cachedSps.IsSome && cachedPps.IsSome
                        let hasSlice =
                            Bitstream.splitAnnexBNals payload
                            |> Array.exists (fun n ->
                                let t = Bitstream.h264NalType n
                                t >= 1 && t <= 5)
                        if not hasSlice then
                            // Parameter-set-only packet (e.g. standalone SPS/PPS)
                            None
                        elif needsKeyframe && (not isKey || not hasSpsPps || dimsOpt.IsNone) then
                            framesDropped <- framesDropped + 1L
                            None
                        else
                            let targetW, targetH =
                                match dimsOpt with
                                | Some (w, h) -> w, h
                                | None -> width, height
                            decodeWithPipe targetW targetH isKey (fun _ -> Container.wrapAviChunk payload)

                    | VP8 ->
                        let isKey = Bitstream.isVp8Keyframe frameBytes
                        if needsKeyframe && not isKey then
                            framesDropped <- framesDropped + 1L
                            None
                        else
                            let dimsOpt =
                                if isKey then Bitstream.parseVp8KeyframeDimensions frameBytes
                                else Some (width, height)
                            match dimsOpt with
                            | None ->
                                framesDropped <- framesDropped + 1L
                                needsKeyframe <- true
                                None
                            | Some (targetW, targetH) ->
                                decodeWithPipe targetW targetH isKey (fun idx -> Container.wrapIvfFrame idx frameBytes)

                    | VP9 ->
                        let isKey = Bitstream.isVp9Keyframe frameBytes
                        if needsKeyframe && not isKey then
                            framesDropped <- framesDropped + 1L
                            None
                        else
                            let dimsOpt =
                                if isKey then Bitstream.parseVp9KeyframeDimensions frameBytes
                                else Some (width, height)
                            match dimsOpt with
                            | None ->
                                framesDropped <- framesDropped + 1L
                                needsKeyframe <- true
                                None
                            | Some (targetW, targetH) ->
                                decodeWithPipe targetW targetH isKey (fun idx -> Container.wrapIvfFrame idx frameBytes))

    interface IDisposable with
        member _.Dispose() =
            lock sync (fun () ->
                if not disposed then
                    disposed <- true
                    closePipe ())

// ============================================================================
// LiveVideoEncoder
// ============================================================================

/// Low-latency live encoder turning BGRA Framebuffers into H.264 Annex-B or VP8 frames.
type LiveVideoEncoder(codec: VideoCodec, width: int, height: int, ?fps: int, ?bitrateKbps: int) =
    do
        if width <= 0 || height <= 0 then invalidArg "width/height" "Dimensions must be positive"
    let sync = obj()
    let targetFps = defaultArg fps 30 |> max 1
    let mutable targetBitrateKbps = defaultArg bitrateKbps 500 |> max 50
    let mutable disposed = false
    let mutable proc: Process option = None
    let mutable forceKeyframePending = true
    let mutable reconfigurePending = false
    let mutable lastFrameWasKeyframe = false
    let mutable lastKeyframeTickMs = -10_000L
    let mutable framesEncoded = 0L

    let isEncodedKeyframe (data: byte[]) : bool =
        match codec with
        | H264 -> Bitstream.isH264Keyframe data
        | VP8 -> Bitstream.isVp8Keyframe data
        | VP9 -> Bitstream.isVp9Keyframe data

    let closePipe () =
        PipeIo.stopProcess proc
        proc <- None

    let startPipe () =
        closePipe ()
        let bitrateArg = sprintf "%dk" targetBitrateKbps
        let bufSizeArg = sprintf "%dk" (targetBitrateKbps * 2)
        let gopArg = string (targetFps * 2)
        let codecArgs =
            match codec with
            | H264 ->
                [ "-c:v"; "libx264"
                  "-preset"; "ultrafast"
                  "-tune"; "zerolatency"
                  "-bf"; "0"
                  "-g"; gopArg
                  "-b:v"; bitrateArg
                  "-maxrate"; bitrateArg
                  "-bufsize"; bufSizeArg
                  "-x264-params"; "repeat-headers=1"
                  "-pix_fmt"; "yuv420p"
                  "-threads"; "1"
                  "-f"; "avi" ]
            | VP8 ->
                [ "-c:v"; "libvpx"
                  "-deadline"; "realtime"
                  "-cpu-used"; "8"
                  "-lag-in-frames"; "0"
                  "-auto-alt-ref"; "0"
                  "-error-resilient"; "1"
                  "-g"; gopArg
                  "-b:v"; bitrateArg
                  "-threads"; "1"
                  "-f"; "ivf" ]
            | VP9 ->
                [ "-c:v"; "libvpx-vp9"
                  "-deadline"; "realtime"
                  "-cpu-used"; "8"
                  "-row-mt"; "1"
                  "-lag-in-frames"; "0"
                  "-auto-alt-ref"; "0"
                  "-error-resilient"; "1"
                  "-g"; gopArg
                  "-b:v"; bitrateArg
                  "-threads"; "1"
                  "-f"; "ivf" ]
        let args =
            [ "-loglevel"; "error"
              "-fflags"; "+nobuffer"
              "-probesize"; "32"
              "-analyzeduration"; "0"
              "-nofind_stream_info"
              "-f"; "rawvideo"
              "-pix_fmt"; "bgra"
              "-s"; sprintf "%dx%d" width height
              "-r"; string targetFps
              "-i"; "pipe:0" ]
            @ codecArgs
            @ [ "-fflags"; "+flush_packets"
                "-flush_packets"; "1"
                "-avioflags"; "direct"
                "pipe:1" ]
        let p = PipeIo.startProcess args
        proc <- Some p
        forceKeyframePending <- false
        reconfigurePending <- false

    let readContainerHeader (p: Process) : bool =
        let stdout = p.StandardOutput.BaseStream
        match codec with
        | H264 -> Container.readAviToMovi stdout
        | VP8 | VP9 ->
            let hdr = Array.zeroCreate<byte> 32
            PipeIo.readExact stdout hdr 0 32

    member _.Codec = codec
    member _.Width = width
    member _.Height = height
    member _.BitrateKbps = lock sync (fun () -> targetBitrateKbps)
    member _.FramesEncoded = lock sync (fun () -> framesEncoded)
    member _.LastFrameWasKeyframe = lock sync (fun () -> lastFrameWasKeyframe)
    member _.Backend = if hasNativeLibvpx () then "ffmpeg-pipe (libvpx probed)" else "ffmpeg-pipe"

    /// Force the next encoded frame to be an IDR / VP8 / VP9 keyframe (with SPS/PPS for H.264).
    /// Debounces duplicate PLI requests inside a 500ms window to avoid ffmpeg respawn storms.
    member _.ForceKeyframe() =
        lock sync (fun () ->
            let nowMs = Environment.TickCount64
            if nowMs - lastKeyframeTickMs >= 500L || proc.IsNone then
                forceKeyframePending <- true)

    /// Update target encoder bitrate dynamically (ignores minor GCC jitter < 10% and < 25 kbps
    /// to avoid unnecessary ffmpeg process respawns).
    member _.SetBitrate(kbps: int) =
        let clamped = max 50 kbps
        lock sync (fun () ->
            let delta = abs (clamped - targetBitrateKbps)
            let threshold = max 25 (targetBitrateKbps / 10)
            if delta >= threshold then
                targetBitrateKbps <- clamped
                reconfigurePending <- true)

    /// Encode raw BGRA bytes (width * height * 4) into a single H.264 Annex-B, VP8, or VP9 frame
    /// along with the exact keyframe flag parsed from the encoded bitstream.
    member _.EncodeBgraWithKeyframeFlag(bgraBytes: byte[]) : (byte[] * bool) option =
        let expected = width * height * 4
        if isNull bgraBytes || bgraBytes.Length < expected then None
        else
            lock sync (fun () ->
                if disposed then None
                else
                    try
                        let mutable justStarted = false
                        let needKey = forceKeyframePending
                        if proc.IsNone || needKey || reconfigurePending then
                            startPipe ()
                            justStarted <- true
                        let p = proc.Value
                        p.StandardInput.BaseStream.Write(bgraBytes, 0, expected)
                        p.StandardInput.BaseStream.Flush()
                        if justStarted && not (readContainerHeader p) then
                            closePipe ()
                            None
                        else
                            let frameOpt =
                                match codec with
                                | H264 -> Container.readAviVideoFrame p.StandardOutput.BaseStream
                                | VP8 | VP9 -> Container.readIvfFrame p.StandardOutput.BaseStream
                            match frameOpt with
                            | Some f ->
                                let isKey = isEncodedKeyframe f || justStarted
                                lastFrameWasKeyframe <- isKey
                                if isKey then lastKeyframeTickMs <- Environment.TickCount64
                                framesEncoded <- framesEncoded + 1L
                                Some (f, isKey)
                            | None ->
                                closePipe ()
                                None
                    with _ ->
                        closePipe ()
                        None)

    /// Encode raw BGRA bytes (width * height * 4) into a single H.264 Annex-B, VP8, or VP9 frame.
    member self.EncodeBgra(bgraBytes: byte[]) : byte[] option =
        self.EncodeBgraWithKeyframeFlag(bgraBytes) |> Option.map fst

    /// Encode a Rbt.Renderer.Framebuffer and return (encodedFrame, isKeyframe).
    member self.EncodeWithKeyframeFlag(fb: Framebuffer) : (byte[] * bool) option =
        if fb.W <> width || fb.H <> height then None
        else
            let byteCount = width * height * 4
            let raw = Array.zeroCreate<byte> byteCount
            let srcBytes = MemoryMarshal.AsBytes<uint32>(fb.Px.Span)
            srcBytes.CopyTo(raw.AsSpan())
            self.EncodeBgraWithKeyframeFlag(raw)

    /// Encode a Rbt.Renderer.Framebuffer into a single H.264 Annex-B, VP8, or VP9 frame.
    member self.Encode(fb: Framebuffer) : byte[] option =
        self.EncodeWithKeyframeFlag(fb) |> Option.map fst

    interface IDisposable with
        member _.Dispose() =
            lock sync (fun () ->
                if not disposed then
                    disposed <- true
                    closePipe ())
