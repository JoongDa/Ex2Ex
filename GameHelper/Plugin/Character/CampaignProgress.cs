namespace GameHelper.Plugin.Character
{
    using System.Numerics;

    public static class CampaignProgress
    {
        public static int? ReadProgressionPenalty(int visited)
        {
            // PoE2 1.0 stores the character's waypoint flags in ServerData, even in a hideout.
            var server = Core.States.InGameStateObject.CurrentAreaInstance.ServerDataObject.Address;
            if (server == 0 || !Core.Process.TryRead(server + 0x2498, out ulong low)
                || !Core.Process.TryRead(server + 0x24A0, out ulong high)) return null;
            return ProgressionPenalty(low, high, visited);
        }

        internal static int? ProgressionPenalty(ulong low, ulong high, int visited)
        {
            // Reject partial reads during area changes. The first 100 waypoint bits follow
            // WorldAreas order from G1_town through G6_6_2. Side activities (including
            // Abyss and Incursion) occupy later bits and do not imply endgame access.
            if (visited <= 0 || BitOperations.PopCount(low) + BitOperations.PopCount(high) != visited)
                return null;
            if ((high & (1UL << (104 - 64))) != 0) return -60; // G_Endgame_Town
            var campaignHigh = high & ((1UL << (100 - 64)) - 1);
            if ((low | campaignHigh) == 0) return null;
            var highest = campaignHigh != 0 ? 64 + BitOperations.Log2(campaignHigh) : BitOperations.Log2(low);
            return highest switch
            {
                >= 92 => -50,
                >= 74 => -40,
                >= 51 => -30,
                >= 33 => -20,
                >= 14 => -10,
                _ => 0,
            };
        }

    }
}
