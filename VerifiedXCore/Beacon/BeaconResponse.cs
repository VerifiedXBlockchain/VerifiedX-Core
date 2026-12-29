namespace VerifiedXCore.Beacon
{
    public class BeaconResponse
    {
        public int Status { get; set; }
        public string Description { get; set; }

        /// <summary>
        /// The node itself refused the asset (its kind, its length, or no room left to keep it): asking the beacon again
        /// gets the same answer, so the download is not retried on its own.
        /// </summary>
        public bool Refused { get; set; }

        /// <summary>
        /// Refused for want of room only (the node's asset storage bound, or the disk's free space): the same download is taken
        /// once room is freed, so it is tried again later rather than parked.
        /// </summary>
        public bool NoRoom { get; set; }

        /// <summary>With <see cref="NoRoom"/>: the length of a file there was no room for, as far as it is known (0: not even for an empty one).</summary>
        public long RoomNeeded { get; set; }
    }
}
