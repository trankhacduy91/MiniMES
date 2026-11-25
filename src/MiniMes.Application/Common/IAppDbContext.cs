using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;
using MiniMes.Domain.Andon;
using MiniMes.Domain.Audit;
using MiniMes.Domain.Execution;
using MiniMes.Domain.Factory;
using MiniMes.Domain.Integration;
using MiniMes.Domain.Machines;
using MiniMes.Domain.Material;
using MiniMes.Domain.Packing;
using MiniMes.Domain.MasterData.Boms;
using MiniMes.Domain.MasterData.Calendar;
using MiniMes.Domain.MasterData.DefectCodes;
using MiniMes.Domain.MasterData.Downtime;
using MiniMes.Domain.MasterData.Equipment;
using MiniMes.Domain.MasterData.Items;
using MiniMes.Domain.MasterData.Routings;
using MiniMes.Domain.Oee;
using MiniMes.Domain.Planning;
using MiniMes.Domain.Quality;
using MiniMes.Domain.Quality.Fai;
using MiniMes.Domain.Users;

namespace MiniMes.Application.Common;

// What use cases may see of the database. Implemented by Infrastructure's AppDbContext.
// Uses EF Core's DbSet (core package only, never the SQL Server provider): handlers write LINQ,
// Infrastructure decides how it reaches SQL Server.
public interface IAppDbContext
{
    // M0: factory model, users, audit
    DbSet<Site> Sites { get; }
    DbSet<Area> Areas { get; }
    DbSet<Line> Lines { get; }
    DbSet<Station> Stations { get; }
    DbSet<AppUser> Users { get; }
    DbSet<AuditLog> AuditLogs { get; }

    // M1: master data
    DbSet<Item> Items { get; }
    DbSet<Bom> Boms { get; }
    DbSet<Routing> Routings { get; }
    DbSet<WorkCenter> WorkCenters { get; }
    DbSet<Machine> Machines { get; }
    DbSet<Shift> Shifts { get; }
    DbSet<PlantCalendarDay> PlantCalendar { get; }
    DbSet<DefectCode> DefectCodes { get; }
    DbSet<DowntimeReason> DowntimeReasons { get; }

    // M2: work orders and serials
    DbSet<WorkOrder> WorkOrders { get; }
    DbSet<WorkOrderMaterial> WorkOrderMaterials { get; }
    DbSet<WorkOrderOperation> WorkOrderOperations { get; }
    DbSet<Serial> Serials { get; }
    DbSet<LabelPrintLog> LabelPrintLogs { get; }

    // M3: shop floor execution
    DbSet<ScanLog> ScanLogs { get; }
    DbSet<RepairLog> RepairLogs { get; }
    DbSet<StationSession> StationSessions { get; }

    // M4: machine connectivity and Andon
    DbSet<MachineEvent> MachineEvents { get; }
    DbSet<MachineStateHistory> MachineStateHistory { get; }
    DbSet<MachineTag> MachineTags { get; }
    DbSet<ProcessValue> ProcessValues { get; }
    DbSet<AndonCall> AndonCalls { get; }
    DbSet<AndonEscalationRule> AndonEscalationRules { get; }

    // M5: OEE
    DbSet<OeeSnapshot> OeeSnapshots { get; }

    // M6: material & traceability
    DbSet<MaterialLot> MaterialLots { get; }
    DbSet<MaterialLoad> MaterialLoads { get; }
    DbSet<SerialComponent> SerialComponents { get; }
    DbSet<LotGenealogy> LotGenealogy { get; }
    DbSet<MaterialVerificationLog> MaterialVerificationLogs { get; }
    DbSet<IqcRecord> IqcRecords { get; }

    // M3b: packing (serial -> carton -> pallet)
    DbSet<PackingSpec> PackingSpecs { get; }
    DbSet<Carton> Cartons { get; }
    DbSet<CartonSerial> CartonSerials { get; }
    DbSet<Pallet> Pallets { get; }

    // M7: quality (inspection, SPC, NCR, Hold, FAI)
    DbSet<InspectionPlan> InspectionPlans { get; }
    DbSet<ControlLimitSet> ControlLimitSets { get; }
    DbSet<Measurement> Measurements { get; }
    DbSet<SpcAlert> SpcAlerts { get; }
    DbSet<Ncr> Ncrs { get; }
    DbSet<HoldRecord> HoldRecords { get; }
    DbSet<FaiTemplate> FaiTemplates { get; }
    DbSet<FaiRecord> FaiRecords { get; }

    // M8: ERP interface (inbox / outbox)
    DbSet<InboxMessage> InboxMessages { get; }
    DbSet<OutboxMessage> OutboxMessages { get; }

    // A unique-index violation (two requests racing past the "already exists" check) comes out as
    // ConflictException (409), so handlers never see provider-specific SQL errors.
    Task<int> SaveChangesAsync(CancellationToken ct = default);

    // For the few use cases that must save more than once atomically (the Excel import needs item ids
    // before it can write BOM lines). The audit interceptor joins this transaction instead of opening one.
    Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken ct = default);

    // Optimistic concurrency (M2): a handler sets the RowVersion the client loaded as the original value,
    // so the UPDATE matches only if nobody changed the row since. DbContext already implements it.
    EntityEntry<TEntity> Entry<TEntity>(TEntity entity) where TEntity : class;

    // M3: a handler that retries after a concurrency conflict forgets what it loaded before reading again.
    ChangeTracker ChangeTracker { get; }
}
