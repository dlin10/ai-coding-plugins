using Demo.Web.Cases.GeneratedModelReturnsArgument;
using Demo.Web.Cases.ProjectOpaqueSwitchesOffGenerated;
using Demo.Web.Cases.OwnPassJoin;
using Demo.Web.Cases.KeptCallbackStaysUnknown;
using Demo.Web.Cases.PollyExecuteInvokesDelegate;
using Demo.Web.Cases.PollyCircuitBreakerCallbackAtExecute;
using Demo.Web.Cases.StructReadThroughWrittenRefParameter;
using Demo.Web.Cases.LocalValueWrittenThroughRef;
using Demo.Web.Cases.MetadataBaseNullableFilledByUnseenWrite;
using Demo.Web.Cases.GenericNullableFilledByUnseenWrite;
using Demo.Web.Cases.ReadonlyStructPastDepthBound;
using Demo.Web.Cases.ProjectModelKeptObject;
using Demo.Web.Cases.ProjectModelTryGetValue;
using Demo.Web.Cases.ProjectModelAwaitedRuns;
using Demo.Web.Cases.ProjectModelReceiverType;
using Demo.Web.Cases.PollyRetryAttempts;
using Demo.Web.Cases.PollyNestedRetry;
using Demo.Web.Cases.AwaitedResultShared;
using Demo.Web.Cases.TaskRunResultShared;
using Demo.Web.Cases.CompletionSourceHandoff;
using Demo.Web.Cases.AwaitedFreshResult;
using Demo.Web.Cases.SpawnBodylessWork;
using Demo.Web.Cases.StructFieldOfSingleton;
using Demo.Web.Cases.StructInArrayCell;
using Demo.Web.Cases.NestedStructField;
using Demo.Web.Cases.StructMutatingMethod;
using Demo.Web.Cases.StructThroughReference;
using Demo.Web.Cases.StructTornWrite;
using Demo.Web.Cases.SpawnedWorkObjectPublished;
using Demo.Web.Cases.StructCopyNotShared;
using Demo.Web.Cases.ReadonlyStructDefensiveCopy;
using Demo.Web.Cases.LambdaVariableCapturedByLocalFunction;
using Demo.Web.Cases.NullableFilledByUnseenWrite;
using Demo.Web.Cases.StructCellWrittenByRefForeach;
using Demo.Web.Cases.StructCopiedThroughTypeParameter;
using Demo.Web.Cases.StructBoxedByPattern;
using Demo.Web.Cases.StructDeconstructedInPlace;
using Demo.Web.Cases.StructDeconstructedThroughInterface;
using Demo.Web.Cases.PairValueReadFromField;
using Demo.Web.Cases.ExclusiveBranchSeeding;
using Demo.Web.Cases.SpawnPerItemInForEach;
using Demo.Web.Cases.ExceptionLeavesSpawningHelper;
// Only a list of calls: every registration, endpoint and startup write lives in its case file, so no
// two cases share a line here that the analysis could mistake for shared state.
using Demo.Web.Cases.ActionSelfOverlap;
using Demo.Web.Cases.AliasTwoFields;
using Demo.Web.Cases.AmbiguousRegistrationScopedWins;
using Demo.Web.Cases.ArrayDisjointConstantIndices;
using Demo.Web.Cases.ArrayDisjointGuardedRanges;
using Demo.Web.Cases.ArrayElementIncrement;
using Demo.Web.Cases.ArrayLengthLoopBound;
using Demo.Web.Cases.ArraySortWritesCells;
using Demo.Web.Cases.DeserializeReturnsNewObject;
using Demo.Web.Cases.RefCallTargetAssignment;
using Demo.Web.Cases.ProjectModelOverridesBuiltIn;
using Demo.Web.Cases.ComparerCreateRunsAtCompare;
using Demo.Web.Cases.ProjectModelHolderFate;
using Demo.Web.Cases.LinqPredicateRunsNow;
using Demo.Web.Cases.LinqWhereRunsOnEnumeration;
using Demo.Web.Cases.LinqWhereTolistRunsInCaller;
using Demo.Web.Cases.LinqTakeKeepsElements;
using Demo.Web.Cases.LinqGroupbyKeyAndElements;
using Demo.Web.Cases.ArraySymbolicIndices;
using Demo.Web.Cases.AsyncTailAcquisition;
using Demo.Web.Cases.AsyncTailEntry;
using Demo.Web.Cases.AsyncVoidCall;
using Demo.Web.Cases.AwaitConditionalTask;
using Demo.Web.Cases.BackgroundStopReadsOwnField;
using Demo.Web.Cases.BranchingJoin;
using Demo.Web.Cases.CalleeJoinsOnAParameter;
using Demo.Web.Cases.ChannelHandoff;
using Demo.Web.Cases.CalleeJoinsOnAllPaths;
using Demo.Web.Cases.ConcurrentBagCountThenAdd;
using Demo.Web.Cases.ConcurrentDictionaryAtomicOps;
using Demo.Web.Cases.ConcurrentDictionaryCompound;
using Demo.Web.Cases.ConcurrentDictionaryEnumerateWhileMutate;
using Demo.Web.Cases.ConcurrentQueueSingleOps;
using Demo.Web.Cases.ConstantArgumentCells;
using Demo.Web.Cases.ConditionalJoinInsideWork;
using Demo.Web.Cases.ConstructionOtherState;
using Demo.Web.Cases.ConstructorLeaksThis;
using Demo.Web.Cases.ContinueWith;
using Demo.Web.Cases.ControllerConstructorStaticCounter;
using Demo.Web.Cases.CustomAsyncLockReleaser;
using Demo.Web.Cases.CustomLockByName;
using Demo.Web.Cases.CustomSliceOffsets;
using Demo.Web.Cases.DeepAccessPathWildcard;
using Demo.Web.Cases.DelegateField;
using Demo.Web.Cases.DiFactoryRegistration;
using Demo.Web.Cases.DiInstanceRegistration;
using Demo.Web.Cases.DiScopedPerRequest;
using Demo.Web.Cases.DiSingletonControllerVsWorker;
using Demo.Web.Cases.DiSingletonSameLockOnInstance;
using Demo.Web.Cases.DispatchReceiverResolvedInPart;
using Demo.Web.Cases.DiTransient;
using Demo.Web.Cases.DictionaryDisjointKeysStructural;
using Demo.Web.Cases.DictionaryIndexerCompound;
using Demo.Web.Cases.DictionaryPairKeyAndValue;
using Demo.Web.Cases.DisposeAsyncConfigureAwait;
using Demo.Web.Cases.DistinctAllocationSites;
using Demo.Web.Cases.EfAddSharedEntity;
using Demo.Web.Cases.EscapeIntoSingleton;
using Demo.Web.Cases.EscapeViaArrayElement;
using Demo.Web.Cases.EscapeViaCapturedClosure;
using Demo.Web.Cases.EscapeViaOutParameter;
using Demo.Web.Cases.EscapeViaStaticAssignment;
using Demo.Web.Cases.EventWaitNotOrdering;
using Demo.Web.Cases.FactoryDistinctCallSites;
using Demo.Web.Cases.FactoryInterfaceDispatch;
using Demo.Web.Cases.FactoryResolvesOtherService;
using Demo.Web.Cases.FactoryReturnsSharedStatic;
using Demo.Web.Cases.FactoryScopedPerRequest;
using Demo.Web.Cases.FieldLikeEventRaisedByWorker;
using Demo.Web.Cases.FieldLikeEventRaisedInRequest;
using Demo.Web.Cases.FireAndForgetVsAwaited;
using Demo.Web.Cases.ForeachOverListElementWrite;
using Demo.Web.Cases.FromServicesActionParameter;
using Demo.Web.Cases.GapMaterialityOrder;
using Demo.Web.Cases.GenericSingletonPerTypeArgument;
using Demo.Web.Cases.GroupSharedHelperManyCallers;
using Demo.Web.Cases.GrpcServiceMethod;
using Demo.Web.Cases.HostedConstructorBeforeRoots;
using Demo.Web.Cases.HostedServiceRegisteredTwice;
using Demo.Web.Cases.HostedStartVsAction;
using Demo.Web.Cases.IndexFromFieldGuarded;
using Demo.Web.Cases.IndexGuardAtCallSite;
using Demo.Web.Cases.IndexOverflowWraps;
using Demo.Web.Cases.InstanceRegistrationTouchesStatic;
using Demo.Web.Cases.InterfaceAddAndCount;
using Demo.Web.Cases.InterfaceCountReadsOnly;
using Demo.Web.Cases.InterfaceDispatchDi;
using Demo.Web.Cases.InterfaceCallReachesOverride;
using Demo.Web.Cases.LateReceiverBaseCall;
using Demo.Web.Cases.PatternBindsTestedObject;
using Demo.Web.Cases.DeconstructCallsSourceMethod;
using Demo.Web.Cases.TypeTestFastPath;
using Demo.Web.Cases.EnumeratorMethodRunsAtMovenext;
using Demo.Web.Cases.ExplicitEnumeratorRunsBody;
using Demo.Web.Cases.InterlockedMixedWithPlainWrite;
using Demo.Web.Cases.IteratorCreatedUnderLock;
using Demo.Web.Cases.IteratorEnumeratedUnderLock;
using Demo.Web.Cases.IteratorEscapesToField;
using Demo.Web.Cases.IteratorHeldMonitor;
using Demo.Web.Cases.JoinSkippedOnException;
using Demo.Web.Cases.JsonSerializeReadsDeep;
using Demo.Web.Cases.KeyEqualityComparer;
using Demo.Web.Cases.LambdaAndLocalFunction;
using Demo.Web.Cases.LibraryTableNoGap;
using Demo.Web.Cases.ListElementFieldWrite;
using Demo.Web.Cases.LocatorScopedViaCreateScope;
using Demo.Web.Cases.LocatorSingletonVsWorker;
using Demo.Web.Cases.LocatorTransientDistinct;
using Demo.Web.Cases.LocatorUnregisteredOpaque;
using Demo.Web.Cases.LockDifferentIdentity;
using Demo.Web.Cases.LockHeldByCaller;
using Demo.Web.Cases.LockIdentityThroughAlias;
using Demo.Web.Cases.LockOnFreshObject;
using Demo.Web.Cases.LockProtectedVsUnprotected;
using Demo.Web.Cases.LoggerArgReadsDeep;
using Demo.Web.Cases.MaybeNullHandle;
using Demo.Web.Cases.MinimalApiLambdaHandler;
using Demo.Web.Cases.MinimalApiReadWrite;
using Demo.Web.Cases.MixedSourceTimer;
using Demo.Web.Cases.MonitorEnterExitSameGate;
using Demo.Web.Cases.MonitorTryEnter;
using Demo.Web.Cases.MutexInProcess;
using Demo.Web.Cases.MutuallyExclusivePaths;
using Demo.Web.Cases.NonActionPublicMethod;
using Demo.Web.Cases.OpaqueTaskSource;
using Demo.Web.Cases.OutAndRefArguments;
using Demo.Web.Cases.ParallelForDisjointIndex;
using Demo.Web.Cases.ParallelForSharedTotal;
using Demo.Web.Cases.ParallelForeach;
using Demo.Web.Cases.ParallelForeachAsync;
using Demo.Web.Cases.PeriodicTimerLoop;
using Demo.Web.Cases.PocoControllerSelfOverlap;
using Demo.Web.Cases.PrimaryConstructorInjection;
using Demo.Web.Cases.PropertyAccessorIncrement;
using Demo.Web.Cases.ReaderWriterLockSlim;
using Demo.Web.Cases.ReceiverSensitivity;
using Demo.Web.Cases.RecursiveSummary;
using Demo.Web.Cases.RefLocalSplitReadModifyWrite;
using Demo.Web.Cases.RefLocalWrite;
using Demo.Web.Cases.ReflectionPrimitiveArgsNoGap;
using Demo.Web.Cases.RefReturnWrite;
using Demo.Web.Cases.RefParameterChainBeyondDepth;
using Demo.Web.Cases.RefReturnChainBeyondDepth;
using Demo.Web.Cases.RmwForms;
using Demo.Web.Cases.RmwSingletonCounter;
using Demo.Web.Cases.RmwThreeLayers;
using Demo.Web.Cases.SameLockViaField;
using Demo.Web.Cases.SemaphoreSlimCapacityOne;
using Demo.Web.Cases.SemaphoreSlimNotAMutex;
using Demo.Web.Cases.SingletonConfiguredInConstructor;
using Demo.Web.Cases.SpanSlicesDisjoint;
using Demo.Web.Cases.SpinLockNotProtection;
using Demo.Web.Cases.StaleReadWithoutDependency;
using Demo.Web.Cases.StartupWriteBeforeRun;
using Demo.Web.Cases.StaticConstructorInitialization;
using Demo.Web.Cases.StaticFieldHttpVsWorker;
using Demo.Web.Cases.StaticListAdd;
using Demo.Web.Cases.SystemThreadingLock;
using Demo.Web.Cases.TaskFactoryStartNew;
using Demo.Web.Cases.TaskHandleAwaitedElsewhere;
using Demo.Web.Cases.TaskHandleJoinOrder;
using Demo.Web.Cases.TaskRunVsParent;
using Demo.Web.Cases.TaskWaitJoin;
using Demo.Web.Cases.ThreadPoolQueueUserWorkItem;
using Demo.Web.Cases.ThreadStartJoin;
using Demo.Web.Cases.ThreadingTimerSelfOverlap;
using Demo.Web.Cases.ThreadingTimerVsAction;
using Demo.Web.Cases.TimerCapturedAlias;
using Demo.Web.Cases.TimerChangeReactivates;
using Demo.Web.Cases.TimerDisposeAsyncAwaited;
using Demo.Web.Cases.TimerDisposeDoesNotJoin;
using Demo.Web.Cases.TimerDisposeWaitHandle;
using Demo.Web.Cases.TimerNeverActivated;
using Demo.Web.Cases.TimerOneShot;
using Demo.Web.Cases.TimerStateSharing;
using Demo.Web.Cases.TimersTimerElapsed;
using Demo.Web.Cases.UnknownCallModelNotNoop;
using Demo.Web.Cases.UnknownLibraryCapturesDelegate;
using Demo.Web.Cases.UnsupportedGuardKept;
using Demo.Web.Cases.VirtualDispatchPointsTo;
using Demo.Web.Cases.VolatileReadWriteFlag;
using Demo.Web.Cases.WhenAllContinueWith;
using Demo.Web.Cases.WhenAllSiblings;
using Demo.Web.Cases.WhenAllSynchronousPrefix;
using Demo.Web.Cases.WhenAnyNoJoin;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddDiSingletonControllerVsWorker()
                .AddMinimalApiReadWrite()
                .AddActionSelfOverlap()
                .AddStaticFieldHttpVsWorker()
                .AddDiScopedPerRequest()
                .AddDiTransient()
                .AddDiSingletonSameLockOnInstance()
                .AddStartupWriteBeforeRun()
                .AddRmwSingletonCounter()
                .AddRmwThreeLayers()
                .AddAliasTwoFields()
                .AddInterfaceDispatchDi()
                .AddVirtualDispatchPointsTo()
                .AddDelegateField()
                .AddLambdaAndLocalFunction()
                .AddEscapeIntoSingleton()
                .AddFactoryReturnsSharedStatic()
                .AddDistinctAllocationSites()
                .AddReceiverSensitivity()
                .AddFactoryDistinctCallSites()
                .AddSameLockViaField()
                .AddLockHeldByCaller()
                .AddSingletonConfiguredInConstructor()
                .AddHostedStartVsAction()
                .AddBackgroundStopReadsOwnField()
                .AddPocoControllerSelfOverlap()
                .AddPrimaryConstructorInjection()
                .AddFromServicesActionParameter()
                .AddMonitorEnterExitSameGate()
                .AddAmbiguousRegistrationScopedWins()
                .AddDiFactoryRegistration()
                .AddDiInstanceRegistration()
                .AddMinimalApiLambdaHandler()
                .AddNonActionPublicMethod()
                .AddHostedServiceRegisteredTwice()
                .AddRmwForms()
                .AddStaleReadWithoutDependency()
                .AddRecursiveSummary()
                .AddGenericSingletonPerTypeArgument()
                .AddEscapeViaArrayElement()
                .AddEscapeViaOutParameter()
                .AddEscapeViaCapturedClosure()
                .AddEscapeViaStaticAssignment()
                .AddLockIdentityThroughAlias()
                .AddDeepAccessPathWildcard()
                .AddCustomLockByName()
                .AddStaticConstructorInitialization()
                .AddGroupSharedHelperManyCallers()
                .AddControllerConstructorStaticCounter()
                .AddConstructionOtherState()
                .AddHostedConstructorBeforeRoots()
                .AddConstructorLeaksThis()
                .AddLocatorSingletonVsWorker()
                .AddLocatorScopedViaCreateScope()
                .AddLocatorTransientDistinct()
                .AddLocatorUnregisteredOpaque()
                .AddFactoryInterfaceDispatch()
                .AddFactoryResolvesOtherService()
                .AddInstanceRegistrationTouchesStatic()
                .AddFactoryScopedPerRequest()
                .AddTaskRunVsParent()
                .AddTaskFactoryStartNew()
                .AddTaskHandleJoinOrder()
                .AddTaskHandleAwaitedElsewhere()
                .AddTaskWaitJoin()
                .AddContinueWith()
                .AddThreadPoolQueueUserWorkItem()
                .AddThreadStartJoin()
                .AddParallelForSharedTotal()
                .AddParallelForeach()
                .AddParallelForeachAsync()
                .AddWhenAllSiblings()
                .AddWhenAllSynchronousPrefix()
                .AddWhenAnyNoJoin()
                .AddFireAndForgetVsAwaited()
                .AddAsyncVoidCall()
                .AddJoinSkippedOnException()
                .AddEventWaitNotOrdering()
                .AddThreadingTimerVsAction()
                .AddThreadingTimerSelfOverlap()
                .AddTimerStateSharing()
                .AddTimerCapturedAlias()
                .AddTimerNeverActivated()
                .AddTimerOneShot()
                .AddTimerChangeReactivates()
                .AddTimerDisposeDoesNotJoin()
                .AddTimerDisposeAsyncAwaited()
                .AddTimerDisposeWaitHandle()
                .AddTimersTimerElapsed()
                .AddPeriodicTimerLoop()
                .AddGrpcServiceMethod()
                .AddAsyncTailEntry()
                .AddAwaitConditionalTask()
                .AddBranchingJoin()
                .AddCalleeJoinsOnAllPaths()
                .AddConditionalJoinInsideWork()
                .AddDisposeAsyncConfigureAwait()
                .AddMaybeNullHandle()
                .AddWhenAllContinueWith()
                .AddVolatileReadWriteFlag()
                .AddSystemThreadingLock()
                .AddMutexInProcess()
                .AddSemaphoreSlimCapacityOne()
                .AddSpinLockNotProtection()
                .AddConcurrentDictionaryAtomicOps()
                .AddConcurrentQueueSingleOps()
                .AddArrayDisjointConstantIndices()
                .AddArrayDisjointGuardedRanges()
                .AddParallelForDisjointIndex()
                .AddSpanSlicesDisjoint()
                .AddMutuallyExclusivePaths()
                .AddUnsupportedGuardKept()
                .AddInterlockedMixedWithPlainWrite()
                .AddLockDifferentIdentity()
                .AddLockProtectedVsUnprotected()
                .AddLockOnFreshObject()
                .AddMonitorTryEnter()
                .AddSemaphoreSlimNotAMutex()
                .AddReaderWriterLockSlim()
                .AddCustomAsyncLockReleaser()
                .AddCalleeJoinsOnAParameter()
                .AddOwnPassJoin()
                .AddArraySymbolicIndices()
                .AddDictionaryDisjointKeysStructural()
                .AddConcurrentDictionaryCompound()
                .AddConcurrentBagCountThenAdd()
                .AddConcurrentDictionaryEnumerateWhileMutate()
                .AddKeyEqualityComparer()
                .AddIndexOverflowWraps()
                .AddIndexGuardAtCallSite()
                .AddIndexFromFieldGuarded()
                .AddConstantArgumentCells()
                .AddRefLocalWrite()
                .AddRefReturnWrite()
                .AddRefParameterChainBeyondDepth()
                .AddRefReturnChainBeyondDepth()
                .AddOutAndRefArguments()
                .AddCustomSliceOffsets()
                .AddIteratorCreatedUnderLock()
                .AddIteratorEnumeratedUnderLock()
                .AddIteratorEscapesToField()
                .AddIteratorHeldMonitor()
                .AddAsyncTailAcquisition()
                .AddJsonSerializeReadsDeep()
                .AddLoggerArgReadsDeep()
                .AddEfAddSharedEntity()
                .AddReflectionPrimitiveArgsNoGap()
                .AddLibraryTableNoGap()
                .AddGapMaterialityOrder()
                .AddOpaqueTaskSource()
                .AddMixedSourceTimer()
                .AddUnknownCallModelNotNoop()
                .AddChannelHandoff()
                .AddUnknownLibraryCapturesDelegate()
                .AddRefLocalSplitReadModifyWrite()
                .AddListElementFieldWrite()
                .AddForeachOverListElementWrite()
                .AddDictionaryPairKeyAndValue()
                .AddArrayElementIncrement()
                .AddArrayLengthLoopBound()
                .AddRefCallTargetAssignment()
                .AddProjectModelOverridesBuiltIn()
                .AddComparerCreateRunsAtCompare()
                .AddProjectModelHolderFate()
                .AddLinqPredicateRunsNow()
                .AddLinqWhereRunsOnEnumeration()
                .AddLinqWhereTolistRunsInCaller()
                .AddLinqTakeKeepsElements()
                .AddLinqGroupbyKeyAndElements()
                .AddDictionaryIndexerCompound()
                .AddPropertyAccessorIncrement()
                .AddInterfaceCountReadsOnly()
                .AddInterfaceAddAndCount()
                .AddInterfaceCallReachesOverride()
                .AddLateReceiverBaseCall()
                .AddPatternBindsTestedObject()
                .AddDeconstructCallsSourceMethod()
                .AddTypeTestFastPath()
                .AddEnumeratorMethodRunsAtMovenext()
                .AddExplicitEnumeratorRunsBody()
                .AddArraySortWritesCells()
                .AddDeserializeReturnsNewObject()
                .AddProjectModelKeptObject()
                .AddFieldLikeEventRaisedByWorker()
                .AddFieldLikeEventRaisedInRequest()
                .AddProjectModelTryGetValue()
                .AddAwaitedResultShared()
                .AddTaskRunResultShared()
                .AddCompletionSourceHandoff()
                .AddAwaitedFreshResult()
                .AddSpawnBodylessWork()
                .AddStructFieldOfSingleton()
                .AddStructInArrayCell()
                .AddNestedStructField()
                .AddStructMutatingMethod()
                .AddStructThroughReference()
                .AddStructTornWrite()
                .AddSpawnedWorkObjectPublished()
                .AddStructCopyNotShared()
                .AddReadonlyStructDefensiveCopy()
                .AddLambdaVariableCapturedByLocalFunction()
                .AddNullableFilledByUnseenWrite()
                .AddStructCellWrittenByRefForeach()
                .AddStructCopiedThroughTypeParameter()
                .AddStructBoxedByPattern()
                .AddStructDeconstructedInPlace()
                .AddStructDeconstructedThroughInterface()
                .AddPairValueReadFromField()
                .AddGenericNullableFilledByUnseenWrite()
                .AddMetadataBaseNullableFilledByUnseenWrite()
                .AddReadonlyStructPastDepthBound()
                .AddStructReadThroughWrittenRefParameter()
                .AddLocalValueWrittenThroughRef()
                .AddGeneratedModelReturnsArgument()
                .AddProjectOpaqueSwitchesOffGenerated()
                .AddKeptCallbackStaysUnknown()
                .AddPollyExecuteInvokesDelegate()
                .AddPollyCircuitBreakerCallbackAtExecute()
                .AddExclusiveBranchSeeding()
                .AddSpawnPerItemInForEach()
                .AddExceptionLeavesSpawningHelper()
                .AddProjectModelAwaitedRuns()
                .AddProjectModelReceiverType()
                .AddPollyRetryAttempts()
                .AddPollyNestedRetry()
                .AddDispatchReceiverResolvedInPart();

var app = builder.Build();

app.ConfigureStartupWriteBeforeRun();
app.MapControllers();
app.MapMinimalApiReadWrite();
app.MapMinimalApiLambdaHandler();
app.MapGrpcServiceMethod();

app.Run();
