using OWSData.Repositories.Interfaces;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace OWSData.Repositories.Implementations.InMemory
{
    public class OWSInstanceLauncherDataRepository : IOWSInstanceLauncherDataRepository
    {
        private int worldServerID;
        private Guid launcherGuid;

        public void SetWorldServerID(int worldServerID)
        {
            Volatile.Write(ref this.worldServerID, worldServerID);
        }

        public int GetWorldServerID()
        {
            return Volatile.Read(ref worldServerID);
        }

        public void SetLauncherGuid(Guid launcherGuid)
        {
            this.launcherGuid = launcherGuid;
        }

        public Guid GetLauncherGuid()
        {
            return launcherGuid;
        }
    }
}
