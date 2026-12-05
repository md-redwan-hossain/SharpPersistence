import * as React from "react";
import * as PopoverPrimitive from "@radix-ui/react-popover";
import { Command as CommandPrimitive } from "cmdk";
import { Check, ChevronsUpDown, Search } from "lucide-react";
import { cn } from "../../lib/utils";

export interface ComboboxOption {
  value: string;
  label: string;
}

interface ComboboxProps {
  value: string;
  onValueChange: (value: string) => void;
  options: ComboboxOption[];
  placeholder?: string;
  searchPlaceholder?: string;
  emptyText?: string;
  disabled?: boolean;
  icon?: React.ReactNode;
  ariaLabel?: string;
  className?: string;
  popoverClassName?: string;
}
export function Combobox({
  value,
  onValueChange,
  options,
  placeholder = "Select...",
  searchPlaceholder = "Search...",
  emptyText = "No matches found.",
  disabled = false,
  icon,
  ariaLabel,
  className,
  popoverClassName,
}: ComboboxProps) {
  const [open, setOpen] = React.useState(false);
  const selected = React.useMemo(
    () => options.find((opt) => opt.value === value),
    [options, value]
  );

  return (
    <PopoverPrimitive.Root open={open} onOpenChange={setOpen}>
      <PopoverPrimitive.Trigger asChild>
        <button
          type="button"
          role="combobox"
          aria-expanded={open}
          aria-label={ariaLabel}
          disabled={disabled}
          className={cn(
            "h-8 inline-flex items-center justify-between gap-2 rounded-md border border-border bg-background px-2.5 text-xs text-foreground outline-none focus:outline-none focus-visible:outline-none focus-visible:ring-0 hover:bg-muted/40 transition-colors cursor-pointer disabled:opacity-50 disabled:pointer-events-none",
            className
          )}
        >
          <span className="flex items-center gap-1.5 min-w-0 truncate">
            {icon && <span className="shrink-0 text-muted-foreground">{icon}</span>}
            <span className="truncate">{selected ? selected.label : placeholder}</span>
          </span>
          <ChevronsUpDown className="w-3.5 h-3.5 shrink-0 text-muted-foreground/80" />
        </button>
      </PopoverPrimitive.Trigger>
      <PopoverPrimitive.Portal>
        <PopoverPrimitive.Content
          align="start"
          sideOffset={4}
          className={cn(
            "z-50 min-w-[var(--radix-popover-trigger-width)] w-max max-w-sm overflow-hidden rounded-md border border-border bg-popover text-popover-foreground shadow-lg outline-none",
            popoverClassName
          )}
        >
          <CommandPrimitive className="flex w-full flex-col overflow-hidden">
            <div className="flex items-center border-b border-border/80 px-2.5">
              <Search className="mr-2 h-3.5 w-3.5 shrink-0 text-muted-foreground" />
              <CommandPrimitive.Input
                placeholder={searchPlaceholder}
                className="flex h-8 w-full bg-transparent py-1.5 text-xs outline-none focus:outline-none focus-visible:outline-none focus-visible:ring-0 placeholder:text-muted-foreground"
              />
            </div>
            <CommandPrimitive.List className="max-h-64 overflow-y-auto p-1">
              <CommandPrimitive.Empty className="py-4 text-center text-xs text-muted-foreground">
                {emptyText}
              </CommandPrimitive.Empty>
              {options.map((opt) => {
                const isSelected = opt.value === value;
                return (
                  <CommandPrimitive.Item
                    key={opt.value}
                    value={opt.label}
                    onSelect={() => {
                      onValueChange(opt.value);
                      setOpen(false);
                    }}
                    className={cn(
                      "relative flex cursor-pointer select-none items-center justify-between gap-2 rounded-sm px-2 py-1.5 text-xs outline-none data-[selected=true]:bg-accent data-[selected=true]:text-accent-foreground",
                      isSelected && "font-medium"
                    )}
                  >
                    <span className="truncate">{opt.label}</span>
                    <Check
                      className={cn(
                        "h-3.5 w-3.5 shrink-0 text-primary",
                        isSelected ? "opacity-100" : "opacity-0"
                      )}
                    />
                  </CommandPrimitive.Item>
                );
              })}
            </CommandPrimitive.List>
          </CommandPrimitive>
        </PopoverPrimitive.Content>
      </PopoverPrimitive.Portal>
    </PopoverPrimitive.Root>
  );
}
