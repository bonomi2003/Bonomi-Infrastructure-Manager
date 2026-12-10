import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@mui/material/styles';
import { EnvironmentsPage, type EnvironmentsApi } from './EnvironmentsPage';
import { buildTheme } from '../theme';
import type { ProjectInfo } from '../api/types';

const projects: ProjectInfo[] = [{
  id: 'p1', name: 'Fiado Digital', company: 'Bonomi Sistemas', description: null,
  environments: [
    { id: 'e1', projectId: 'p1', projectName: 'Fiado Digital', name: 'Principal', kind: 'Production', description: null, servers: 5, applications: 1 },
    { id: 'e2', projectId: 'p1', projectName: 'Fiado Digital', name: 'Testes', kind: 'Development', description: null, servers: 0, applications: 0 },
  ],
}];

function renderPage(canManage = true) {
  const api: EnvironmentsApi = {
    listProjects: vi.fn(() => Promise.resolve(projects)),
    createProject: vi.fn(() => Promise.resolve({ ...projects[0], id: 'p2', name: 'Loja', environments: [] })),
    createEnvironment: vi.fn(() => Promise.resolve(projects[0].environments[1])),
    deleteEnvironment: vi.fn(() => Promise.resolve()),
  };
  const onChanged = vi.fn();
  render(<ThemeProvider theme={buildTheme('dark')}><EnvironmentsPage api={api} canManage={canManage} onChanged={onChanged} /></ThemeProvider>);
  return { api, onChanged };
}

describe('EnvironmentsPage', () => {
  it('lista projetos e ambientes com uso (SDD §19.1)', async () => {
    renderPage();
    const row = (await screen.findByText('Principal')).closest('tr')!;
    expect(within(row).getByText('5')).toBeInTheDocument();
    expect(screen.getByText('Desenvolvimento')).toBeInTheDocument();
  });

  it('só exclui ambiente sem servidores nem aplicações', async () => {
    const { api, onChanged } = renderPage();
    const used = (await screen.findByText('Principal')).closest('tr')!;
    expect(within(used).getByRole('button', { name: 'Excluir Principal' })).toBeDisabled();
    await userEvent.click(screen.getByRole('button', { name: 'Excluir Testes' }));
    expect(api.deleteEnvironment).toHaveBeenCalledWith('e2');
    expect(onChanged).toHaveBeenCalled();
  });

  it('cria ambiente em um projeto', async () => {
    const { api } = renderPage();
    await userEvent.click(await screen.findByRole('button', { name: 'Novo ambiente' }));
    await userEvent.type(screen.getByLabelText('Nome do ambiente'), 'Homologação');
    await userEvent.click(screen.getByRole('button', { name: 'Criar' }));
    expect(api.createEnvironment).toHaveBeenCalledWith({ projectId: 'p1', name: 'Homologação', kind: 'Production', description: null });
  });

  it('cria projeto', async () => {
    const { api } = renderPage();
    await userEvent.click(await screen.findByRole('button', { name: 'Novo projeto' }));
    await userEvent.type(screen.getByLabelText('Nome do projeto'), 'Loja');
    await userEvent.click(screen.getByRole('button', { name: 'Criar' }));
    expect(api.createProject).toHaveBeenCalledWith({ name: 'Loja', company: null, description: null });
  });

  it('sem permissão não mostra ações', async () => {
    renderPage(false);
    await screen.findByText('Principal');
    expect(screen.queryByRole('button', { name: 'Novo ambiente' })).toBeNull();
    expect(screen.queryByRole('button', { name: /Excluir/ })).toBeNull();
  });
});
