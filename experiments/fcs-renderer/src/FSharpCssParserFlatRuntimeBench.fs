module FSharpCssParserFlatRuntimeBench

let isWhitespace c =
    if c = ' ' then 1L
    elif c = '\t' then 1L
    elif c = '\n' then 1L
    elif c = '\r' then 1L
    else 0L

let scanStylesheet (input: string) inputLength repeats =
    let mutable total = 0L
    let mutable iter = 0L
    while iter < repeats do
        let mutable pos = 0L
        let mutable rules = 0L
        let mutable checksum = 0L
        while pos < inputLength do
            while pos < inputLength && isWhitespace input.[int pos] <> 0L do
                pos <- pos + 1L
            let selectorStart = pos
            while pos < inputLength && input.[int pos] <> '{' && input.[int pos] <> ';' && input.[int pos] <> '}' do
                pos <- pos + 1L
            let selectorLen = pos - selectorStart
            if pos < inputLength && input.[int pos] = '{' then
                rules <- rules + 1L
                pos <- pos + 1L
                let mutable declarations = 0L
                let mutable blockChecksum = 0L
                while pos < inputLength && input.[int pos] <> '}' do
                    while pos < inputLength && isWhitespace input.[int pos] <> 0L do
                        pos <- pos + 1L
                    let propertyStart = pos
                    while pos < inputLength && input.[int pos] <> ':' && input.[int pos] <> ';' && input.[int pos] <> '}' do
                        pos <- pos + 1L
                    let propertyLen = pos - propertyStart
                    if pos < inputLength && input.[int pos] = ':' then
                        pos <- pos + 1L
                        let valueStart = pos
                        while pos < inputLength && input.[int pos] <> ';' && input.[int pos] <> '}' do
                            pos <- pos + 1L
                        let valueLen = pos - valueStart
                        declarations <- declarations + 1L
                        blockChecksum <- blockChecksum + propertyLen + valueLen
                    if pos < inputLength && input.[int pos] = ';' then
                        pos <- pos + 1L
                    while pos < inputLength && isWhitespace input.[int pos] <> 0L do
                        pos <- pos + 1L
                if pos < inputLength && input.[int pos] = '}' then
                    pos <- pos + 1L
                checksum <- checksum + selectorLen + blockChecksum + declarations
            elif pos < inputLength && input.[int pos] = ';' then
                pos <- pos + 1L
            elif pos < inputLength && input.[int pos] = '}' then
                pos <- pos + 1L
            elif pos < inputLength then
                pos <- pos + 1L
        total <- total + checksum + rules
        iter <- iter + 1L
    total

let render () =
    scanStylesheet ".card { width: 10px; height: 20px; color: rgb(1, 2, 3); }" 61L 64L
