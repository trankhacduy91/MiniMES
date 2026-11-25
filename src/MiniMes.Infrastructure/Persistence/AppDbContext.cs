using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using MiniMes.Application.Common;
using MiniMes.Domain.Andon;
using MiniMes.Domain.Audit;
using MiniMes.Domain.Common;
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
using MiniMes.Infrastructure.Persistence.Configurations;
using MiniMes.Infrastructure.Persistence.Configurations.Quality;

namespace MiniMes.Infrastructure.Persistence;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options), IAppDbContext
{
    // M0: factory model, users, audit
    public DbSet<Site> Sites => Set<Site>();
    public DbSet<Area> Areas => Set<Area>();
    public DbSet<Line> Lines => Set<Line>();
    public DbSet<Station> Stations => Set<Station>();
    public DbSet<AppUser> Users => Set<AppUser>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();

    // M1: master data
    public DbSet<Item> Items => Set<Item>();
    public DbSet<Bom> Boms => Set<Bom>();
    public DbSet<Routing> Routings => Set<Routing>();
    public DbSet<WorkCenter> WorkCenters => Set<WorkCenter>();
    public DbSet<Machine> Machines => Set<Machine>();
    public DbSet<Shift> Shifts => Set<Shift>();
    public DbSet<PlantCalendarDay> PlantCalendar => Set<PlantCalendarDay>();
    public DbSet<DefectCode> DefectCodes => Set<DefectCode>();
    public DbSet<DowntimeReason> DowntimeReasons => Set<DowntimeReason>();

    // M2: work orders and serials
    public DbSet<WorkOrder> WorkOrders => Set<WorkOrder>();
    public DbSet<WorkOrderMaterial> WorkOrderMaterials => Set<WorkOrderMaterial>();
    public DbSet<WorkOrderOperation> WorkOrderOperations => Set<WorkOrderOperation>();
    public DbSet<Serial> Serials => Set<Serial>();
    public DbSet<LabelPrintLog> LabelPrintLogs => Set<LabelPrintLog>();

    // M3: shop floor execution
    public DbSet<ScanLog> ScanLogs => Set<ScanLog>();
    public DbSet<RepairLog> RepairLogs => Set<RepairLog>();
    public DbSet<StationSession> StationSessions => Set<StationSession>();

    public DbSet<MachineEvent> MachineEvents => Set<MachineEvent>();
    public DbSet<MachineStateHistory> MachineStateHistory => Set<MachineStateHistory>();
    public DbSet<MachineTag> MachineTags => Set<MachineTag>();
    public DbSet<ProcessValue> ProcessValues => Set<ProcessValue>();
    public DbSet<AndonCall> AndonCalls => Set<AndonCall>();
    public DbSet<AndonEscalationRule> AndonEscalationRules => Set<AndonEscalationRule>();
    public DbSet<OeeSnapshot> OeeSnapshots => Set<OeeSnapshot>();
    public DbSet<MaterialLot> MaterialLots => Set<MaterialLot>();
    public DbSet<MaterialLoad> MaterialLoads => Set<MaterialLoad>();
    public DbSet<SerialComponent> SerialComponents => Set<SerialComponent>();
    public DbSet<LotGenealogy> LotGenealogy => Set<LotGenealogy>();
    public DbSet<MaterialVerificationLog> MaterialVerificationLogs => Set<MaterialVerificationLog>();
    public DbSet<IqcRecord> IqcRecords => Set<IqcRecord>();
    public DbSet<PackingSpec> PackingSpecs => Set<PackingSpec>();
    public DbSet<Carton> Cartons => Set<Carton>();
    public DbSet<CartonSerial> CartonSerials => Set<CartonSerial>();
    public DbSet<Pallet> Pallets => Set<Pallet>();
    public DbSet<InspectionPlan> InspectionPlans => Set<InspectionPlan>();
    public DbSet<ControlLimitSet> ControlLimitSets => Set<ControlLimitSet>();
    public DbSet<Measurement> Measurements => Set<Measurement>();
    public DbSet<SpcAlert> SpcAlerts => Set<SpcAlert>();
    public DbSet<Ncr> Ncrs => Set<Ncr>();
    public DbSet<HoldRecord> HoldRecords => Set<HoldRecord>();
    public DbSet<FaiTemplate> FaiTemplates => Set<FaiTemplate>();
    public DbSet<FaiRecord> FaiRecords => Set<FaiRecord>();
    public DbSet<InboxMessage> InboxMessages => Set<InboxMessage>();   // M8
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    public Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken ct = default)
        => Database.BeginTransactionAsync(ct);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
        WorkOrderConfiguration.AddSequences(modelBuilder);
        MaterialLotConfiguration.AddSequences(modelBuilder);
        CartonConfiguration.AddSequences(modelBuilder);
        NcrConfiguration.AddSequences(modelBuilder);
    }

    // The one place that turns save conflicts into 409: a stale RowVersion (lost update), or a unique-index
    // violation (two requests raced past the handler's "already exists" check, or two releases of one WO: EF sends
    // the child INSERTs before the parent UPDATE, so the loser hits a child index first). A 409, not a 500.
    public override async Task<int> SaveChangesAsync(CancellationToken ct = default)
    {
        try
        {
            return await base.SaveChangesAsync(ct);
        }
        // RowVersion no longer matches: someone saved this row after the caller loaded it (M2 spec 2.2).
        catch (DbUpdateConcurrencyException)
        {
            throw new ConflictException("This record was changed by another user. Reload and try again.");
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            throw new ConflictException("This record was just created or changed by someone else. Reload and try again.");
        }
    }
}
