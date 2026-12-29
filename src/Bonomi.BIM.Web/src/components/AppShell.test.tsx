import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { AppShell } from './AppShell';

describe('AppShell', () => {
  it('exibe a marca e todos os itens do menu do protótipo', () => {
    render(<AppShell mode="dark" onToggleMode={() => {}}><div>conteúdo</div></AppShell>);
    expect(screen.getByText('BONOMI')).toBeInTheDocument();
    expect(screen.getByText('Infrastructure Manager')).toBeInTheDocument();
    for (const item of ['Visão geral', 'Servidores', 'Containers', 'Bancos', 'Sincronização', 'Failover',
      'Aplicações', 'Incidentes', 'Alertas', 'Auditoria', 'Configurações']) {
      expect(screen.getAllByText(item).length).toBeGreaterThan(0);
    }
    expect(screen.getByText('conteúdo')).toBeInTheDocument();
    expect(screen.queryByText('Deployments')).not.toBeInTheDocument(); // fora do MVP
    expect(screen.queryByText('Backups')).not.toBeInTheDocument(); // histórico fica em Bancos
  });

  it('alterna tema claro/escuro (RNF002)', async () => {
    const toggle = vi.fn();
    render(<AppShell mode="dark" onToggleMode={toggle}><div /></AppShell>);
    await userEvent.click(screen.getByRole('button', { name: /tema claro/i }));
    expect(toggle).toHaveBeenCalled();
  });

  it('esconde os itens sem permissão (SDD §40)', () => {
    render(<AppShell mode="dark" onToggleMode={() => {}} hidden={['Usuários']}><div /></AppShell>);
    expect(screen.queryByText('Usuários')).not.toBeInTheDocument();
    expect(screen.getAllByText('Meus dados').length).toBeGreaterThan(0);
  });

  it('navega pelo menu', async () => {
    const onSelect = vi.fn();
    render(<AppShell mode="dark" onToggleMode={() => {}} selected="Visão geral" onSelect={onSelect}><div /></AppShell>);
    await userEvent.click(screen.getAllByText('Containers')[0]);
    expect(onSelect).toHaveBeenCalledWith('Containers');
  });

  it('troca o ambiente pelo seletor da barra (RF009)', async () => {
    const onEnv = vi.fn();
    const envs = [
      { id: 'e1', projectId: 'p', projectName: 'Fiado Digital', name: 'Produção', kind: 'Production', description: null, servers: 1, applications: 0 },
      { id: 'e2', projectId: 'p', projectName: 'Loja', name: 'Homologação', kind: 'Staging', description: null, servers: 0, applications: 0 },
    ];
    render(<AppShell mode="dark" onToggleMode={() => {}} environments={envs} environmentId="e1" onEnvironmentChange={onEnv}><div /></AppShell>);
    await userEvent.click(screen.getByRole('combobox', { name: 'Ambiente' }));
    await userEvent.click(await screen.findByRole('option', { name: 'Loja / Homologação' }));
    expect(onEnv).toHaveBeenCalledWith('e2');
  });
});
