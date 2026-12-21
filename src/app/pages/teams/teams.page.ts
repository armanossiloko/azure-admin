import { CommonModule } from '@angular/common';
import { ChangeDetectionStrategy, Component, effect, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { TeamDto, TeamsApi, UpdateTeamRequest, apiErrorMessage } from '../../api';
import { SelectedOrgService } from '../../services/selected-org.service';

@Component({
  changeDetection: ChangeDetectionStrategy.Eager,
  standalone: true,
  selector: 'app-teams-page',
  imports: [CommonModule, FormsModule],
  templateUrl: './teams.page.html'
})
export class TeamsPage {
  private readonly selectedOrg = inject(SelectedOrgService);
  private readonly teamsApi = inject(TeamsApi);

  protected readonly teams = signal<TeamDto[]>([]);
  protected readonly error = signal<string | null>(null);
  protected readonly info = signal<string | null>(null);
  protected readonly busy = signal(false);

  protected readonly newName = signal('');
  protected readonly newParentId = signal<string>('');

  protected readonly editingId = signal<string | null>(null);
  protected readonly editName = signal('');
  protected readonly editParentId = signal('');

  constructor() {
    effect(() => {
      this.selectedOrg.selectedOrgId();
      void this.refresh();
    });
  }

  protected async refresh(): Promise<void> {
    this.error.set(null);
    try {
      const rows = await this.teamsApi.teamsList({
        organizationId: this.selectedOrg.selectedOrgId() ?? undefined
      });
      this.teams.set(rows ?? []);
    } catch {
      this.error.set('Failed to load teams.');
    }
  }

  protected parentName(parentId: string | null | undefined): string {
    if (!parentId) return '—';
    const t = this.teams().find(x => x.id === parentId);
    return t?.name ?? parentId;
  }

  protected parentOptions(excludeId?: string | null): TeamDto[] {
    return this.teams().filter(t => t.id !== excludeId);
  }

  protected startEdit(team: TeamDto): void {
    this.editingId.set(team.id);
    this.editName.set(team.name);
    this.editParentId.set(team.parentTeamId ?? '');
    this.error.set(null);
    this.info.set(null);
  }

  protected cancelEdit(): void {
    this.editingId.set(null);
  }

  protected async saveEdit(team: TeamDto): Promise<void> {
    const name = this.editName().trim();
    if (!name) {
      this.error.set('Team name is required.');
      return;
    }

    const parent = this.editParentId().trim();
    const clearParent = !parent && !!team.parentTeamId;
    const parentChanged = parent !== (team.parentTeamId ?? '');

    this.busy.set(true);
    this.error.set(null);
    this.info.set(null);
    try {
      const body: UpdateTeamRequest = { name, clearParent };
      if (!clearParent && parentChanged && parent) body.parentTeamId = parent;

      await this.teamsApi.teamsUpdate({ id: team.id, body });
      this.editingId.set(null);
      this.info.set('Team updated.');
      await this.refresh();
    } catch (e: unknown) {
      this.error.set(apiErrorMessage(e));
    } finally {
      this.busy.set(false);
    }
  }

  protected async create(): Promise<void> {
    const name = this.newName().trim();
    if (!name) {
      this.error.set('Team name is required.');
      return;
    }
    this.busy.set(true);
    this.error.set(null);
    this.info.set(null);
    try {
      const pid = this.newParentId().trim();
      await this.teamsApi.teamsCreate({ body: { name, parentTeamId: pid ? pid : null } });
      this.newName.set('');
      this.newParentId.set('');
      this.info.set('Team created.');
      await this.refresh();
    } catch (e: unknown) {
      this.error.set(apiErrorMessage(e));
    } finally {
      this.busy.set(false);
    }
  }

  protected async remove(team: TeamDto): Promise<void> {
    if (!confirm(`Delete team “${team.name}”?`)) return;
    this.busy.set(true);
    this.error.set(null);
    this.info.set(null);
    try {
      await this.teamsApi.teamsDelete({ id: team.id });
      this.info.set('Team removed.');
      await this.refresh();
    } catch (e: unknown) {
      this.error.set(apiErrorMessage(e));
    } finally {
      this.busy.set(false);
    }
  }
}
