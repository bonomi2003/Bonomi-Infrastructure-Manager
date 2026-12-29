import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { UsersPage, type UsersApi } from './UsersPage';
import type { UserAccount } from '../api/types';

const users: UserAccount[] = [
  { id: 'u1', email: 'admin@bim.local', roles: ['SuperAdmin'], twoFactorEnabled: true, displayName: 'Alcimar', disabled: false },
  { id: 'u2', email: 'ana@bim.local', roles: ['Approver'], twoFactorEnabled: true, displayName: 'Ana', disabled: false },
  { id: 'u3', email: 'rui@bim.local', roles: ['Viewer'], twoFactorEnabled: false, displayName: null, disabled: true },
];

function renderPage() {
  const api: UsersApi = {
    listUsers: vi.fn(() => Promise.resolve(users)),
    createUser: vi.fn(() => Promise.resolve(users[1])),
    updateUser: vi.fn(() => Promise.resolve(users[1])),
    setUserDisabled: vi.fn(() => Promise.resolve()),
    resetUserPassword: vi.fn(() => Promise.resolve()),
    resetUserMfa: vi.fn(() => Promise.resolve()),
  };
  const onOpenProfile = vi.fn();
  render(<UsersPage api={api} currentUserId="u1" onOpenProfile={onOpenProfile} />);
  return { api, onOpenProfile };
}
const row = async (email: string) => (await screen.findByText(email)).closest('tr')!;

describe('UsersPage (SDD §40)', () => {
  it('lista perfil, MFA e situação', async () => {
    renderPage();
    expect(within(await row('ana@bim.local')).getByText('Aprovador')).toBeInTheDocument();
    expect(within(await row('rui@bim.local')).getByText('Desativado')).toBeInTheDocument();
  });

  it('cria um aprovador', async () => {
    const { api } = renderPage();
    await userEvent.click(await screen.findByRole('button', { name: /novo usuário/i }));
    const save = screen.getByRole('button', { name: /^salvar$/i });
    await userEvent.type(screen.getByLabelText(/^nome/i), 'Bia');
    await userEvent.type(screen.getByLabelText(/^e-mail/i), 'bia@bim.local');
    await userEvent.type(screen.getByLabelText(/^senha/i), 'curta');
    await userEvent.click(screen.getByRole('checkbox', { name: /aprovador/i }));
    expect(save).toBeDisabled();
    await userEvent.clear(screen.getByLabelText(/^senha/i));
    await userEvent.type(screen.getByLabelText(/^senha/i), 'Us3r!Senha-Forte');
    await userEvent.click(save);
    expect(api.createUser).toHaveBeenCalledWith({ email: 'bia@bim.local', password: 'Us3r!Senha-Forte', roles: ['Approver'], displayName: 'Bia' });
  });

  it('edita nome e perfis', async () => {
    const { api } = renderPage();
    await userEvent.click(within(await row('ana@bim.local')).getByRole('button', { name: /editar/i }));
    await userEvent.click(screen.getByRole('checkbox', { name: /^leitura/i }));
    await userEvent.click(screen.getByRole('button', { name: /^salvar$/i }));
    expect(api.updateUser).toHaveBeenCalledWith('u2', { displayName: 'Ana', roles: ['Approver', 'Viewer'] });
  });

  it('confirma antes de desativar e de redefinir o MFA', async () => {
    const { api } = renderPage();
    await userEvent.click(within(await row('ana@bim.local')).getByRole('button', { name: /desativar/i }));
    expect(api.setUserDisabled).not.toHaveBeenCalled();
    await userEvent.click(screen.getByRole('button', { name: /^confirmar$/i }));
    expect(api.setUserDisabled).toHaveBeenCalledWith('u2', true);
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    await userEvent.click(within(await row('ana@bim.local')).getByRole('button', { name: /redefinir mfa/i }));
    await userEvent.click(screen.getByRole('button', { name: /^confirmar$/i }));
    expect(api.resetUserMfa).toHaveBeenCalledWith('u2');
  });

  it('redefine a senha e reativa', async () => {
    const { api } = renderPage();
    await userEvent.click(within(await row('rui@bim.local')).getByRole('button', { name: /redefinir senha/i }));
    await userEvent.type(screen.getByLabelText(/nova senha/i), 'N0va!Senha-Forte');
    await userEvent.click(screen.getByRole('button', { name: /^salvar$/i }));
    expect(api.resetUserPassword).toHaveBeenCalledWith('u3', 'N0va!Senha-Forte');
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    await userEvent.click(within(await row('rui@bim.local')).getByRole('button', { name: /reativar/i }));
    await userEvent.click(screen.getByRole('button', { name: /^confirmar$/i }));
    expect(api.setUserDisabled).toHaveBeenCalledWith('u3', false);
  });

  it('a própria conta só leva a Meus dados', async () => {
    const { onOpenProfile } = renderPage();
    const mine = await row('admin@bim.local');
    expect(within(mine).queryByRole('button', { name: /desativar|editar/i })).not.toBeInTheDocument();
    await userEvent.click(within(mine).getByRole('button', { name: /meus dados/i }));
    expect(onOpenProfile).toHaveBeenCalled();
  });

  it('mostra o erro do servidor no diálogo', async () => {
    const { api } = renderPage();
    (api.updateUser as ReturnType<typeof vi.fn>).mockRejectedValueOnce(new Error('Escolha ao menos um perfil válido.'));
    await userEvent.click(within(await row('ana@bim.local')).getByRole('button', { name: /editar/i }));
    await userEvent.click(screen.getByRole('button', { name: /^salvar$/i }));
    expect(await screen.findByText(/ao menos um perfil/i)).toBeInTheDocument();
  });
});
