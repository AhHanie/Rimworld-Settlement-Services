using System;
using System.Collections.Generic;
using Verse;
using Verse.AI;

namespace Settlement_Services.Services.Land
{
    public sealed class JobDriver_LeaveSettlementLandByVehicle : JobDriver
    {
        private const string Unavailable = LandPlotService.Key + "VehicleExitUnavailable";

        public override bool TryMakePreToilReservations(bool errorOnFailed) =>
            pawn.Spawned && pawn.Reserve(TargetA, job, errorOnFailed: errorOnFailed);

        public override bool? IsSameJobAs(Job other) => job.targetA == other.targetA && job.count == other.count;

        protected override IEnumerable<Toil> MakeNewToils()
        {
            ILandPlotTransport transport = LandPlotParties.Optional;
            AddFinishAction(_ => transport?.StopVehicleExit(pawn, job));

            // Restore the saved job's end rotation on the follower after loading.
            bool restoreRotation = true;
            Toil drive = Toils_Goto.GotoCell(TargetIndex.A, PathEndMode.OnCell);
            Action startPath = drive.initAction;
            drive.initAction = () =>
            {
                string blocked = transport == null ? Unavailable : transport.PrepareVehicleExit(pawn, job);
                if (Reject(blocked)) return;
                Map.pawnDestinationReservationManager.Reserve(pawn, job, TargetA.Cell);
                restoreRotation = false;
                startPath();
            };
            drive.tickAction = () =>
            {
                bool arrived = false;
                string blocked = transport == null ? Unavailable : transport.CheckVehicleExitPath(pawn, job, restoreRotation, out arrived);
                restoreRotation = false;
                if (!Reject(blocked) && arrived) ReadyForNextToil();
            };
            yield return drive;

            Toil leave = ToilMaker.MakeToil("LeaveSettlementLandByVehicle");
            leave.defaultCompleteMode = ToilCompleteMode.Never;
            // Arrival can be notified inside the vehicle pather. Despawn from the job tick.
            leave.tickAction = () =>
            {
                if (!pawn.Spawned || pawn.jobs.curDriver != this || pawn.CurJob != job) return;
                string blocked = transport == null ? Unavailable : transport.DepartFromPassage(pawn, job);
                if (!Reject(blocked) && pawn.Spawned && pawn.jobs.curDriver == this)
                    EndJobWith(JobCondition.Succeeded);
            };
            yield return leave;
        }

        public override void Notify_PatherFailed() => Reject(LandPlotService.Key + "VehicleExitNoPath");

        private bool Reject(string blocked)
        {
            if (blocked == null) return false;
            LandPlotService.Reject(blocked);
            if (pawn.Spawned && pawn.jobs.curDriver == this)
                pawn.jobs.EndCurrentJob(JobCondition.Incompletable, startNewJob: false);
            return true;
        }
    }
}
