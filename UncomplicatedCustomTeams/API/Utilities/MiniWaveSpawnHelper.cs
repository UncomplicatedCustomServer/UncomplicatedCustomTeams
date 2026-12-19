using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MapGeneration;
using NorthwoodLib.Pools;
using PlayerRoles;
using PlayerRoles.FirstPersonControl;
using PlayerRoles.FirstPersonControl.Spawnpoints;
using PlayerRoles.FirstPersonControl.Spawnpoints.SpawnSequences;
using UncomplicatedCustomTeams.API.Enums;
using UnityEngine;

namespace UncomplicatedCustomTeams.Utilities;

public static class MiniWaveSpawnHelper
{
    private static readonly Dictionary<RoleTypeId, ISequencedSpawnpointHandler[]> CachedHandlers = [];

    private static readonly RoleTypeId[] NtfReferenceRoles =
    [
        RoleTypeId.NtfPrivate,
        RoleTypeId.NtfSergeant,
        RoleTypeId.NtfSpecialist,
        RoleTypeId.NtfCaptain
    ];

    private static readonly RoleTypeId[] ChaosReferenceRoles =
    [
        RoleTypeId.ChaosRifleman,
        RoleTypeId.ChaosConscript,
        RoleTypeId.ChaosMarauder,
        RoleTypeId.ChaosRepressor
    ];

    public static bool IsMiniWave(this WaveType waveType) =>
        waveType is WaveType.NtfMiniWave or WaveType.ChaosMiniWave;

    public static bool TryGetMiniWaveSpawnpoint(
        WaveType waveType,
        ReferenceHub spawningHub,
        out Vector3 position,
        out float horizontalRotation)
    {
        position = Vector3.zero;
        horizontalRotation = 0f;

        if (!TryGetWaveInfo(waveType, out RoleTypeId[] referenceRoles, out Faction faction))
            return false;

        if (!TryResolveHandlers(referenceRoles, out ISequencedSpawnpointHandler[] handlers) || handlers is null || handlers.Length == 0)
            return false;

        float[] priorities = new float[handlers.Length];
        float maxPriority = float.MinValue;

        for (int i = 0; i < handlers.Length; i++)
        {
            priorities[i] = GetPriority(handlers[i], spawningHub, faction);
            if (priorities[i] > maxPriority)
                maxPriority = priorities[i];
        }

        ISequencedSpawnpointHandler selectedHandler = null;

        if (maxPriority == float.MinValue)
        {
            double oldestStartTime = double.MaxValue;
            foreach (ISequencedSpawnpointHandler handler in handlers)
            {
                if (handler.SequenceHandler is null)
                    continue;

                if (selectedHandler is null || handler.SequenceHandler.StartTime < oldestStartTime)
                {
                    selectedHandler = handler;
                    oldestStartTime = handler.SequenceHandler.StartTime;
                }
            }

            selectedHandler?.SequenceHandler?.ServerForceResetSpawnSequence();
        }
        else
        {
            List<ISequencedSpawnpointHandler> bestHandlers = ListPool<ISequencedSpawnpointHandler>.Shared.Rent();
            for (int i = 0; i < handlers.Length; i++)
            {
                if (priorities[i] == maxPriority)
                    bestHandlers.Add(handlers[i]);
            }

            if (bestHandlers.Count > 0)
                selectedHandler = bestHandlers[UnityEngine.Random.Range(0, bestHandlers.Count)];

            ListPool<ISequencedSpawnpointHandler>.Shared.Return(bestHandlers);
        }

        if (selectedHandler is null)
            return false;

        bool success = selectedHandler.TryGetSpawnpoint(out position, out horizontalRotation);
        if (success && selectedHandler.SequenceHandler is { IsReset: true })
        {
            selectedHandler.SequenceHandler.ServerStartSpawnSequence(faction);
        }

        return success;
    }

    private static bool TryGetWaveInfo(WaveType waveType, out RoleTypeId[] referenceRoles, out Faction faction)
    {
        switch (waveType)
        {
            case WaveType.NtfMiniWave:
                referenceRoles = NtfReferenceRoles;
                faction = Faction.FoundationStaff;
                return true;

            case WaveType.ChaosMiniWave:
                referenceRoles = ChaosReferenceRoles;
                faction = Faction.FoundationEnemy;
                return true;

            default:
                referenceRoles = [];
                faction = Faction.Unclassified;
                return false;
        }
    }

    private static bool TryResolveHandlers(RoleTypeId[] referenceRoles, out ISequencedSpawnpointHandler[] handlers)
    {
        foreach (RoleTypeId role in referenceRoles)
        {
            if (TryGetHandlersForRole(role, out handlers) && handlers is { Length: > 0 })
                return true;
        }

        handlers = null;
        return false;
    }

    private static bool TryGetHandlersForRole(RoleTypeId referenceRole, out ISequencedSpawnpointHandler[] handlers)
    {
        if (CachedHandlers.TryGetValue(referenceRole, out handlers))
            return handlers.Length > 0;

        if (ConditionalSpawnpointHandler.RoleSpawnpoints.TryGetValue(referenceRole, out var byReason) &&
            byReason.TryGetValue(RoleChangeReason.RespawnMiniwave, out var existing) &&
            existing.Length > 0)
        {
            CachedHandlers[referenceRole] = existing;
            handlers = existing;
            return true;
        }

        if (!PlayerRoleLoader.TryGetRoleTemplate(referenceRole, out PlayerRoleBase roleTemplate))
        {
            handlers = null;
            return false;
        }

        ConditionalSpawnpointHandler conditionalHandler = roleTemplate.GetComponentInChildren<ConditionalSpawnpointHandler>(true);
        if (conditionalHandler is null)
        {
            handlers = null;
            return false;
        }

        foreach (ConditionalSpawnpointHandler.SerializedSpawnpoint entry in conditionalHandler._conditionalSpawnpoints)
        {
            if (entry.Condition != RoleChangeReason.RespawnMiniwave)
                continue;

            ISequencedSpawnpointHandler[] combined =
            [
                .. entry.ElevatorSpawnpoints?.OfType<ISequencedSpawnpointHandler>() ?? [],
            .. entry.BulkheadSpawnpoints?.OfType<ISequencedSpawnpointHandler>() ?? []
            ];

            if (combined.Length > 0)
            {
                CachedHandlers[referenceRole] = combined;
                handlers = combined;
                return true;
            }
        }

        handlers = null;
        return false;
    }

    private static float GetPriority(ISequencedSpawnpointHandler spawnpoint, ReferenceHub spawningHub, Faction faction)
    {
        ISpawnSequenceHandler sequenceHandler = spawnpoint.SequenceHandler;
        if (sequenceHandler is null)
            return float.MinValue;

        if (sequenceHandler.CanBeUsedByCurrentFaction)
            return sequenceHandler.CurrentFaction == faction ? float.MaxValue : float.MinValue;

        if (!sequenceHandler.IsReset)
            return float.MinValue;

        RoomIdentifier room = sequenceHandler.Room;
        Vector3 position = sequenceHandler.Position;
        float totalDistance = 0f;
        int enemyCount = 0;

        foreach (ReferenceHub hub in ReferenceHub.AllHubs)
        {
            if (hub == spawningHub || hub.GetFaction() == faction)
                continue;

            if (!hub.TryGetCurrentRoom(out RoomIdentifier hubRoom) || hubRoom != room)
                continue;

            totalDistance += Vector3.Distance(position, hub.GetPosition());
            enemyCount++;
        }

        return enemyCount != 0 ? totalDistance / enemyCount : 0f;
    }
}