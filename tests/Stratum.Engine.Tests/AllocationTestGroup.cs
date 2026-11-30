using Stratum.Engine.Tests;
using Xunit.v3;

[assembly: CollectionBehavior(typeof(AllocationTestGroupFactory))]

namespace Stratum.Engine.Tests;

/// <summary>Isolates allocation budgets from other tests and their process-wide meter listeners.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AllocationTestGroup
{
    public const string Name = "Allocation budgets";
}

/// <summary>Includes database allocation tests without changing their class or other collection assignments.</summary>
public sealed class AllocationTestGroupFactory(IXunitTestAssembly assembly) : IXunitTestCollectionFactory
{
    private readonly CollectionPerClassTestCollectionFactory _defaults = new(assembly);

    public string DisplayName => "Per-class collections with isolated allocation budgets";

    public IXunitTestCollection Get(Type testClass) =>
        _defaults.Get(testClass == typeof(Database.StratumDbTests) ? typeof(SSTable.TableAllocationTests) : testClass);
}
