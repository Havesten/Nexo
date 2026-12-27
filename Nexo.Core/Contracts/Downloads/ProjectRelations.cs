using System.Collections.Immutable;

namespace Nexo.Core.Contracts.Downloads;

internal enum ProjectRelationKind { Required, Optional, Embedded, Incompatible, Integration }

internal sealed record RelatedReference(ResourceDependency Dependency, ProjectRelationKind Kind);
internal sealed record ProjectRelation(string Consumer, string Provider, ProjectRelationKind Kind, string? Scope = null, bool Issue = false);

internal sealed record RelatedProject(string Key, string Name, string Source, string Id, string? Version = null,
    string? FileId = null, string? Description = null, string? Wiki = null, bool Unresolved = false);

internal sealed record ProjectRelations(string Root, ImmutableArray<RelatedProject> Projects,
    ImmutableArray<ProjectRelation> Edges, bool Partial);
