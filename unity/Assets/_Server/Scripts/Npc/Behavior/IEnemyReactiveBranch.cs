/// <summary>Reactive Priority が副作用なしに選択可否を先読みする枝。</summary>
public interface IEnemyReactiveBranch
{
    bool CanRun { get; }
}
