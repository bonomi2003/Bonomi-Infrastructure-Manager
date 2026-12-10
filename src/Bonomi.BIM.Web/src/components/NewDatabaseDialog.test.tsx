import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { NewDatabaseDialog } from './NewDatabaseDialog';
import type { OperationAccepted } from '../api/types';

const accepted: OperationAccepted = { operationId: 'op1', status: 'Pending', operationType: 'CreateDatabase', message: 'ok' };
const servers = [{ id: 's1', name: 'SQL-01' }, { id: 's2', name: 'SQL-02' }];

function setup(create = vi.fn((_s: string, _b: { name: string; recoveryModel: string; collation: string | null }) => Promise.resolve(accepted))) {
  const onCreated = vi.fn();
  const onClose = vi.fn();
  render(<NewDatabaseDialog servers={servers} create={create} onCreated={onCreated} onClose={onClose} />);
  return { create, onCreated, onClose };
}

describe('NewDatabaseDialog (SDD §25.4, D31)', () => {
  it('cria com FULL por padrão e sem collation', async () => {
    const { create, onCreated } = setup();
    await userEvent.type(screen.getByLabelText('Nome do banco'), 'Fiado_Testes');
    await userEvent.click(screen.getByRole('button', { name: 'Criar' }));

    await waitFor(() => expect(create).toHaveBeenCalledWith('s1', { name: 'Fiado_Testes', recoveryModel: 'FULL', collation: null }));
    expect(onCreated).toHaveBeenCalledWith('Fiado_Testes', 'SQL-01', accepted);
  });

  it('valida o nome antes de enviar', async () => {
    const { create } = setup();
    await userEvent.type(screen.getByLabelText('Nome do banco'), 'nome com espaço');
    expect(screen.getByText(/letras, números, _ ou -/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Criar' })).toBeDisabled();
    await userEvent.clear(screen.getByLabelText('Nome do banco'));
    await userEvent.type(screen.getByLabelText('Nome do banco'), 'master');
    expect(screen.getByRole('button', { name: 'Criar' })).toBeDisabled();
    expect(create).not.toHaveBeenCalled();
  });

  it('mostra o erro do BIM', async () => {
    setup(vi.fn(() => Promise.reject(new Error('O banco Fiado já existe.'))));
    await userEvent.type(screen.getByLabelText('Nome do banco'), 'Fiado');
    await userEvent.click(screen.getByRole('button', { name: 'Criar' }));
    expect(await screen.findByText('O banco Fiado já existe.')).toBeInTheDocument();
  });
});
