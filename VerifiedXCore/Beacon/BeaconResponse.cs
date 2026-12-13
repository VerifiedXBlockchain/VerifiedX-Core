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
    }
}
