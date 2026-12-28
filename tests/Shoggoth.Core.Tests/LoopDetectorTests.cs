using Shoggoth.Core.Agents;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Юнит-тесты детектора лупов (LOOP_GUARD.md §3): два канала (запрос/ответ),
/// +1 за повтор, затухание -1 за два чистых хода (пол 0), эскалация warn/stop.
/// </summary>
public class LoopDetectorTests
{
    private const string CallA = "shell:cmd-a";
    private const string CallB = "shell:cmd-b";
    private const string CallC = "shell:cmd-c";
    private const string CallD = "shell:cmd-d";
    private const string CallE = "shell:cmd-e";
    private const string ResA = "result-a";
    private const string ResB = "result-b";

    private static LoopDetector New(int warn = 5, int stop = 10) => new(warn, stop);

    [Fact]
    public void FirstObservation_NoScore()
    {
        var d = New();
        d.Observe(CallA, ResA);
        Assert.Equal(0, d.Score);
        Assert.Equal(LoopDetectorAction.None, d.Action);
    }

    [Fact]
    public void RepeatedCallAndResult_AddsTwoPerIteration()
    {
        var d = New();
        d.Observe(CallA, ResA); // baseline
        d.Observe(CallA, ResA); // +2
        Assert.Equal(2, d.Score);
    }

    [Fact]
    public void RepeatedCallOnly_AddsOne()
    {
        var d = New();
        d.Observe(CallA, ResA);
        d.Observe(CallA, ResB); // call repeat, result differs → +1
        Assert.Equal(1, d.Score);
    }

    [Fact]
    public void RepeatedResultOnly_AddsOne()
    {
        var d = New();
        d.Observe(CallA, ResA);
        d.Observe(CallB, ResA); // result repeat, call differs → +1
        Assert.Equal(1, d.Score);
    }

    [Fact]
    public void TwoCleanTurns_DecrementOne()
    {
        var d = New();
        d.Observe(CallA, ResA);
        d.Observe(CallA, ResA); // score 2
        d.Observe(CallB, ResB); // clean 1
        Assert.Equal(2, d.Score);
        d.Observe(CallA, ResC()); // clean 2 → -1
        Assert.Equal(1, d.Score);
    }

    private static string ResC() => "result-c";

    [Fact]
    public void Decay_FloorsAtZero()
    {
        var d = New();
        d.Observe(CallA, ResA);
        d.Observe(CallB, ResB); // clean 1
        d.Observe(CallA, ResC()); // clean 2 → -1 → floor 0
        Assert.Equal(0, d.Score);
        d.Observe(CallB, ResD()); // clean 1 (streak reset after decrement) → no further change
        Assert.Equal(0, d.Score);
    }

    private static string ResD() => "result-d";

    private static string ResE() => "result-e";

    [Fact]
    public void Decay_BelowThreshold_ThenRecross_WarnsAgain()
    {
        var d = New(warn: 5, stop: 100);
        d.Observe(CallA, ResA); // baseline, 0
        d.Observe(CallA, ResA); // 2
        d.Observe(CallA, ResA); // 4
        d.Observe(CallA, ResA); // 6 → Warn (пересечение порога)
        Assert.Equal(LoopDetectorAction.Warn, d.Action);

        // Затухание ниже порога: две чистые итерации → -1 (6→5), ещё две → 5→4.
        d.Observe(CallB, ResB); // clean 1
        d.Observe(CallC, ResC()); // clean 2 → 5
        d.Observe(CallD, ResD()); // clean 1
        d.Observe(CallE, ResE()); // clean 2 → 4 (< warn, цикл эскалации сброшен)
        Assert.Equal(4, d.Score);

        // Повторный рост до порога → снова предупреждение (пересечение после
        // затухания не должно молча пропускаться).
        d.Observe(CallA, ResA); // clean (vs E) → 4
        d.Observe(CallA, ResA); // +2 → 6 → Warn
        Assert.Equal(LoopDetectorAction.Warn, d.Action);
    }

    [Fact]
    public void Escalation_WarnThenStop()
    {
        var d = New(warn: 5, stop: 10);
        d.Observe(CallA, ResA);
        // Repeat to climb: each repeat adds 2.
        var warned = false;
        var stopped = false;
        for (var i = 0; i < 12 && !stopped; i++)
        {
            d.Observe(CallA, ResA);
            if (d.Action == LoopDetectorAction.Warn) warned = true;
            if (d.Action == LoopDetectorAction.Stop) stopped = true;
        }

        Assert.True(warned, "должно было сработать предупреждение");
        Assert.True(stopped, "должна была сработать остановка");
        Assert.Equal(LoopDetectorAction.Stop, d.Action);
    }

    [Fact]
    public void NullChannel_NotPenalized()
    {
        var d = New();
        d.Observe(null, null);
        d.Observe(null, null);
        Assert.Equal(0, d.Score);
    }

    [Fact]
    public void Reset_ClearsScore()
    {
        var d = New();
        d.Observe(CallA, ResA);
        d.Observe(CallA, ResA);
        Assert.Equal(2, d.Score);
        d.Reset();
        Assert.Equal(0, d.Score);
    }

    // — Восстановление счёта из истории (LOOP_GUARD.md §7) —

    [Fact]
    public void Restore_BelowWarn_NoImmediateAction()
    {
        var d = New(warn: 5, stop: 10);
        d.Restore(3);
        Assert.Equal(3, d.Score);
        d.Observe(CallA, ResA); // baseline, повторения нет
        Assert.Equal(LoopDetectorAction.None, d.Action);
        Assert.Equal(3, d.Score);
    }

    [Fact]
    public void Restore_AboveWarn_WarnsOnlyAfterFiveMore()
    {
        var d = New(warn: 5, stop: 10);
        d.Restore(6);
        d.Observe(CallA, ResA); // baseline: 6-6=0 < 5, 6 != 5 → молча
        Assert.Equal(LoopDetectorAction.None, d.Action);
        d.Observe(CallA, ResA); // +2 → 8; 8-6=2 < 5 → всё ещё молча
        Assert.Equal(LoopDetectorAction.None, d.Action);
        Assert.Equal(8, d.Score);
    }

    [Fact]
    public void Restore_NearStop_RepeatStops()
    {
        var d = New(warn: 5, stop: 10);
        d.Restore(9); // кламп stop-1
        d.Observe(CallA, ResA); // baseline: 9 < 10 → не стоп
        Assert.Equal(LoopDetectorAction.None, d.Action);
        d.Observe(CallA, ResA); // +2 → 11 >= 10 → Stop
        Assert.Equal(LoopDetectorAction.Stop, d.Action);
    }

    [Fact]
    public void Restore_Negative_FloorsAtZero()
    {
        var d = New();
        d.Restore(-5);
        Assert.Equal(0, d.Score);
    }

    [Fact]
    public void Restore_EqualToWarnThreshold_NoImmediateWarn()
    {
        // Restore обещает «предупреждение только после новых +5»: восстановленный
        // счёт, РАВНЫЙ порогу, не должен триггерить warn на первой же итерации
        // (баг: условие «Score == WarnThreshold» срабатывало на восстановленном
        // счёте до первого же повторного осмотра).
        var d = New(warn: 5, stop: 10);
        d.Restore(5);
        d.Observe(CallA, ResA); // baseline: 5 == warn, но уже «предупреждено»
        Assert.Equal(LoopDetectorAction.None, d.Action);
        Assert.Equal(5, d.Score);
    }

    [Fact]
    public void SitsAtWarnThreshold_NoRepeatWarn()
    {
        // Счёт стоит ровно на пороге (чистые итерации не двигают счёт, пока
        // не накопится streak затухания): повторный warn каждую итерацию —
        // спам в inbox, детектор должен молчать до затухания/роста.
        var d = New(warn: 5, stop: 100);
        d.Observe(CallA, ResA); // baseline: 0
        // Только канал вызова повторяется (результат каждый новый): +1 за итерацию.
        d.Observe(CallA, ResB); // 1
        d.Observe(CallA, ResC()); // 2
        d.Observe(CallA, ResD()); // 3
        d.Observe(CallA, ResE()); // 4
        d.Observe(CallA, ResF()); // 5 → пересечение порога → Warn

        Assert.Equal(5, d.Score);
        Assert.Equal(LoopDetectorAction.Warn, d.Action);

        // Счёт замирает на 5 (чистая итерация: streak 1, затухания ещё нет):
        // повторного предупреждения на этом уровне НЕ должно быть (баг:
        // «Score == WarnThreshold» предупреждал заново каждую итерацию).
        d.Observe(CallB, ResG()); // чистая vs A/F: streak 1, счёт 5
        Assert.Equal(LoopDetectorAction.None, d.Action);
        d.Observe(CallC, ResH()); // чистая vs B/G: streak 2 → затухание 5→4
        Assert.Equal(4, d.Score);
    }

    private static string ResF() => "result-f";
    private static string ResG() => "result-g";
    private static string ResH() => "result-h";
}