import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { useState } from 'react';
import { FolderPicker, type FolderApi } from './FolderPicker';
import type { Operation } from '../api/types';

const op = (over: Partial<Operation>): Operation => ({
  id: 'op1', serverId: 's1', operationType: 'BrowseFolders', status: 'Succeeded', target: null, requestedBy: null,
  createdAt: '2026-12-10T11:00:00Z', finishedAt: '2026-12-10T11:00:05Z', result: null, error: null, ...over,
});

const tree = JSON.stringify({
  roots: [{ name: '/ship', path: '/ship', children: [
    { name: 'sql01', path: '/ship/sql01', children: [] },
    { name: 'sql02', path: '/ship/sql02', children: [{ name: 'LabDb', path: '/ship/sql02/LabDb', children: [] }] },
  ] }],
  truncated: false,
});

function setup(api: Partial<FolderApi> = {}) {
  const full: FolderApi = {
    browseFolders: vi.fn((_: string) => Promise.resolve({ operationId: 'op1', status: 'Pending', operationType: 'BrowseFolders', message: '' })),
    testShippingPath: vi.fn((_: string, _p: string) => Promise.resolve({ operationId: 'op2', status: 'Pending', operationType: 'TestShippingPath', message: '' })),
    getOperation: vi.fn((id: string) => Promise.resolve(id === 'op1' ? op({ result: tree }) : op({ id, operationType: 'TestShippingPath' }))),
    ...api,
  };
  const onChange = vi.fn();
  function Host() {
    const [v, setV] = useState('');
    return <FolderPicker serverId="s1" serverName="SQL-01" label="Pasta de entrega" value={v} onChange={(x) => { setV(x); onChange(x); }} api={full} pollMs={1} />;
  }
  render(<Host />);
  return { api: full, onChange };
}

describe('FolderPicker', () => {
  it('pede a lista ao agente e escolhe uma pasta', async () => {
    const { api, onChange } = setup();
    await userEvent.click(screen.getByRole('button', { name: 'Procurar' }));
    expect(api.browseFolders).toHaveBeenCalledWith('s1');
    await userEvent.click(await screen.findByRole('button', { name: 'sql02' }));
    await userEvent.click(screen.getByRole('button', { name: 'Usar esta pasta' }));
    expect(onChange).toHaveBeenLastCalledWith('/ship/sql02');
    expect(screen.getByLabelText(/Pasta de entrega/)).toHaveValue('/ship/sql02');
  });

  it('mostra o motivo quando o agente não tem raízes', async () => {
    setup({ getOperation: vi.fn(() => Promise.resolve(op({ result: JSON.stringify({ roots: [], truncated: false, error: 'Nenhuma raiz configurada neste agente (Agent__SqlServer__ShippingRoots__0).' }) }))) });
    await userEvent.click(screen.getByRole('button', { name: 'Procurar' }));
    expect(await screen.findByText(/Nenhuma raiz configurada/)).toBeInTheDocument();
  });

  it('testa a gravação e mostra sucesso ou o erro do agente', async () => {
    const getOperation = vi.fn()
      .mockResolvedValueOnce(op({ id: 'op2', status: 'Running' }))
      .mockResolvedValueOnce(op({ id: 'op2', status: 'Succeeded' }))
      .mockResolvedValueOnce(op({ id: 'op2', status: 'Failed', error: "'\\\\SQL-02\\bim-inbox' não é um caminho absoluto neste servidor." }));
    const { api } = setup({ getOperation });
    const testButton = screen.getByRole('button', { name: 'Testar' });
    expect(testButton).toBeDisabled();
    await userEvent.type(screen.getByLabelText(/Pasta de entrega/), '/ship/sql02');
    await userEvent.click(testButton);
    expect(api.testShippingPath).toHaveBeenCalledWith('s1', '/ship/sql02');
    expect(await screen.findByText(/SQL-01 conseguiu gravar/)).toBeInTheDocument();

    await userEvent.click(screen.getByRole('button', { name: 'Testar' }));
    expect(await screen.findByText(/não é um caminho absoluto/)).toBeInTheDocument();
  });

  it('sem servidor escolhido não deixa procurar', () => {
    render(<FolderPicker serverId="" serverName="" label="Pasta" value="" onChange={() => {}} api={{} as FolderApi} />);
    expect(screen.getByRole('button', { name: 'Procurar' })).toBeDisabled();
  });
});
