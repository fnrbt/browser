module FSharpHtmlParserFlatRuntimeBench

let isWhitespace c =
    if c = ' ' then 1L
    elif c = '\t' then 1L
    elif c = '\n' then 1L
    elif c = '\r' then 1L
    else 0L

let isIdentChar c =
    if c >= 'a' && c <= 'z' then 1L
    elif c >= 'A' && c <= 'Z' then 1L
    elif c >= '0' && c <= '9' then 1L
    elif c = '-' then 1L
    elif c = '_' then 1L
    else 0L

let scanDocument (input: string) inputLength repeats =
    let mutable total = 0L
    let mutable iter = 0L
    while iter < repeats do
        let mutable pos = 0L
        let mutable tagCount = 0L
        let mutable textBytes = 0L
        let mutable checksum = 0L
        while pos < inputLength do
            if input.[int pos] = '<' then
                tagCount <- tagCount + 1L
                pos <- pos + 1L
                let nameStart = pos
                while pos < inputLength && isIdentChar input.[int pos] <> 0L do
                    pos <- pos + 1L
                let nameLen = pos - nameStart
                let mutable attrCount = 0L
                let mutable tagChecksum = nameLen
                while pos < inputLength && input.[int pos] <> '>' && input.[int pos] <> '/' do
                    while pos < inputLength && isWhitespace input.[int pos] <> 0L do
                        pos <- pos + 1L
                    let attrNameStart = pos
                    while pos < inputLength
                          && isWhitespace input.[int pos] = 0L
                          && input.[int pos] <> '='
                          && input.[int pos] <> '>'
                          && input.[int pos] <> '/' do
                        pos <- pos + 1L
                    let attrNameLen = pos - attrNameStart
                    let mutable attrValueLen = 0L
                    if pos < inputLength && input.[int pos] = '=' then
                        pos <- pos + 1L
                        if pos < inputLength && input.[int pos] = '"' then
                            pos <- pos + 1L
                            let valueStart = pos
                            while pos < inputLength && input.[int pos] <> '"' do
                                pos <- pos + 1L
                            attrValueLen <- pos - valueStart
                            if pos < inputLength && input.[int pos] = '"' then
                                pos <- pos + 1L
                        else
                            let valueStart = pos
                            while pos < inputLength && isWhitespace input.[int pos] = 0L && input.[int pos] <> '>' do
                                pos <- pos + 1L
                            attrValueLen <- pos - valueStart
                    let attrLen = attrNameLen + attrValueLen
                    if attrLen > 0L then
                        attrCount <- attrCount + 1L
                        tagChecksum <- tagChecksum + attrLen
                if pos < inputLength && input.[int pos] = '/' then
                    pos <- pos + 1L
                if pos < inputLength && input.[int pos] = '>' then
                    pos <- pos + 1L
                checksum <- checksum + tagChecksum + attrCount
            else
                let textStart = pos
                while pos < inputLength && input.[int pos] <> '<' do
                    pos <- pos + 1L
                textBytes <- textBytes + pos - textStart
        total <- total + checksum + tagCount + textBytes
        iter <- iter + 1L
    total

let render () =
    scanDocument "<div class=\"card\"><span data-x=1>hi</span><br/></div>" 53L 64L
