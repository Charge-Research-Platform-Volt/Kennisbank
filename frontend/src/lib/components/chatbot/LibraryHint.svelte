<script lang="ts">
	import { LibraryBig } from '@lucide/svelte';
	import { sourceHref } from '#lib/chat/render.js';
	import type { LibraryHintItem } from '#lib/state/hub-connection.svelte.js';

	let {
		projectHadHits,
		items,
		disabled = false,
		onSearch
	}: {
		projectHadHits: boolean;
		items: LibraryHintItem[];
		disabled?: boolean;
		/** Switches library search on and asks the same question again; left out when there's no question to repeat */
		onSearch?: () => void;
	} = $props();
</script>

<div
	class="flex flex-wrap items-center gap-x-3 gap-y-1 rounded-md border border-dashed px-3 py-2 text-xs text-muted-foreground"
>
	<LibraryBig size={14} class="shrink-0" />
	<span class="min-w-0 flex-1">
		{#if !projectHadHits}Nothing in this project matched.{/if}
		{#if items.length > 0}
			{projectHadHits
				? 'The library also has matches outside this project:'
				: 'The library has matches:'}
			{#each items as item (item.id)}
				<span class="hint-item">
					<a
						href={sourceHref(item)}
						target="_blank"
						rel="noopener noreferrer"
						class="text-foreground underline underline-offset-2 hover:opacity-70"
					>
						{item.name}
					</a>
				</span>
			{/each}
		{:else}
			The whole library might have more.
		{/if}
	</span>

	{#if onSearch}
		<button
			type="button"
			class="shrink-0 cursor-pointer font-medium text-foreground hover:underline disabled:cursor-default disabled:opacity-50"
			{disabled}
			onclick={onSearch}
		>
			Search the library too
		</button>
	{/if}
</div>

<style>
	/* Separators in CSS: markup whitespace between the link and a comma would render as a space */
	.hint-item:not(:last-child)::after {
		content: ', ';
	}
	.hint-item:last-child::after {
		content: '.';
	}
</style>
