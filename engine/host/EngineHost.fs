/// Installs the .NET engine's font store (Browser.Fonts, its catalog delivered by
/// Browser.FontCache). Text is measured and shaped in the engine; images, iframe documents, fonts
/// and canvas/video frames reach it as completions (Browser.EngineResources.settle). Every .NET
/// entry point that lays out or paints calls `install` once at start-up.
module Browser.EngineHost

let install () =
    Browser.FontCache.installStore ()
