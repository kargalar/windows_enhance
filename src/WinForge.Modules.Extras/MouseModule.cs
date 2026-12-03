namespace WinForge.Modules.Extras;

public sealed class MouseModule : CombinedModule
{
    public MouseModule() : base(
        new Part("spotlight-enabled", "Fare işaretçisi", new MouseSpotlightModule())) { }

    public override string Id => "mouse";
    public override string Name => "Fare İşaretçisi";
    public override string Category => "Fare";
    public override string Description => "Tıklama halkalarını, işaretçi vurgusunu ve imleç artısını özelleştirin.";
}
