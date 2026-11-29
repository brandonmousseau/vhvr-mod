namespace ValheimVRMod.Utilities
{
    sealed class BowReleaseBuffer
    {
        private bool pending;

        public void Capture(bool pulling, bool released)
        {
            pending |= pulling && released;
        }

        public bool Consume(bool released)
        {
            bool result = pending || released;
            pending = false;
            return result;
        }
    }
}
